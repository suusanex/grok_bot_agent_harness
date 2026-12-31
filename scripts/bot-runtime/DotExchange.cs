using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;

namespace BotRuntime;

// 独立ホスト向けのファイル交換層。受付・判断・記憶・公開・再開は共通 Outreach へ委譲する。
static class DotExchange
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly int[] DefaultWatchRetryDelaysMs = [2000, 5000, 15000, 30000, 60000];

    private readonly record struct DirectoryScanResult(DirectoryOutcome Outcome, DateTimeOffset? NextRetryAtUtc);

    public static async Task<JsonObject> RunAsync(
        Dictionary<string, string> flags,
        Func<string, Task<AgentRun>>? launch = null,
        CancellationToken cancellationToken = default,
        BotCatalog? catalog = null,
        IReadOnlyList<int>? watchRetryDelaysMs = null)
    {
        var retryDelays = watchRetryDelaysMs ?? DefaultWatchRetryDelaysMs;
        string Need(string key) => flags.TryGetValue(key, out var s) && !string.IsNullOrWhiteSpace(s)
            ? s : throw new RuntimeFailure("usage", "Missing --" + key);

        catalog ??= BotCatalog.Resolve(flags);
        var supportedDotBots = catalog.Bots
            .Where(b => b.AllowDotExchange)
            .Select(b => b.BotId)
            .ToHashSet(StringComparer.Ordinal);

        var dataRoot = Path.GetFullPath(Need("data-root"));
        var remote = Need("remote");
        var branch = flags.GetValueOrDefault("branch", "main");
        var exchangeDir = flags.TryGetValue("exchange-dir", out var customExchange) && !string.IsNullOrWhiteSpace(customExchange)
            ? Path.GetFullPath(customExchange)
            : Path.Combine(dataRoot, "dot-exchange");
        var mode = flags.GetValueOrDefault("mode", "once");
        if (mode is not ("once" or "watch"))
            throw new RuntimeFailure("usage", "Expected --mode once or watch");
        var requestKey = flags.GetValueOrDefault("request-key");
        if (requestKey is not null && (mode != "once" || !Regex.IsMatch(requestKey, @"\A[a-f0-9]{64}\z")))
            throw new RuntimeFailure("usage", "Expected a 64-digit lowercase hex --request-key in once mode.");
        var openclawAgent = flags.GetValueOrDefault("openclaw-agent");

        var fallbackSeconds = 300;
        if (flags.TryGetValue("fallback-seconds", out var fallbackRaw) && (!int.TryParse(fallbackRaw, out fallbackSeconds) || fallbackSeconds < 0))
            throw new RuntimeFailure("usage", "Expected non-negative --fallback-seconds");

        int? maxSeconds = null;
        if (flags.TryGetValue("max-seconds", out var maxRaw))
        {
            if (!int.TryParse(maxRaw, out var parsedMax) || parsedMax < 1)
                throw new RuntimeFailure("usage", "Expected positive --max-seconds");
            maxSeconds = parsedMax;
        }

        var allowedBots = ParseAllowedBots(catalog, supportedDotBots, flags.GetValueOrDefault("bots"));
        Directory.CreateDirectory(exchangeDir);

        ExclusiveLock? hostLock = null;
        try
        {
            hostLock = new ExclusiveLock(Path.Combine(dataRoot, "locks", "dot-exchange-host.lock"));
        }
        catch (RuntimeFailure ex) when (ex.Code == "lock_held")
        {
            return new JsonObject
            {
                ["status"] = "busy",
                ["message"] = "Another dot-exchange host is running."
            };
        }

        using (hostLock)
        {
            var logPath = Path.Combine(exchangeDir, "host.log.jsonl");
            var startLog = new JsonObject
            {
                ["event"] = "host_started",
                ["mode"] = mode,
                ["exchange_dir"] = exchangeDir,
                ["bots"] = new JsonArray(allowedBots.OrderBy(b => b, StringComparer.Ordinal).Select(b => (JsonNode)b).ToArray()),
                ["at_utc"] = DateTimeOffset.UtcNow.ToString("O")
            };
            if (mode == "watch")
            {
                startLog["watcher"] = "FileSystemWatcher";
                startLog["fallback_seconds"] = fallbackSeconds;
            }
            AppendLog(logPath, startLog);

            if (mode == "once")
            {
                if (requestKey is not null)
                {
                    var directory = Path.Combine(exchangeDir, requestKey);
                    if (!File.Exists(Path.Combine(directory, "request.json")))
                        throw new RuntimeFailure("invalid_request", "The specified exchange request does not exist.");
                    var scan = await ProcessDirectoryAsync(catalog, directory, dataRoot, remote, branch, allowedBots,
                        logPath, launch, openclawAgent, isWatchMode: false, retryDelays);
                    return new JsonObject { ["status"] = scan.Outcome.ToString().ToLowerInvariant(), ["mode"] = mode };
                }
                var (summary, _) = await ScanOnceAsync(catalog, dataRoot, remote, branch, exchangeDir, allowedBots, logPath, launch, openclawAgent, isWatchMode: false, retryDelays);
                summary["status"] = "ok";
                summary["mode"] = "once";
                return summary;
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            ConsoleCancelEventHandler cancelHandler = (_, e) =>
            {
                e.Cancel = true;
                linkedCts.Cancel();
            };
            Console.CancelKeyPress += cancelHandler;

            var signal = new SemaphoreSlim(0, 1);
            int dirty = 0;
            int watcherError = 0;
            void SignalWakeup(bool fromError)
            {
                if (fromError) Interlocked.Exchange(ref watcherError, 1);
                if (Interlocked.Exchange(ref dirty, 1) == 0)
                {
                    try { signal.Release(); }
                    catch (SemaphoreFullException) { }
                    catch (ObjectDisposedException) { }
                }
            }

            FileSystemWatcher? watcher = null;
            try
            {
                watcher = CreateWatcher(exchangeDir, SignalWakeup);
                var deadline = maxSeconds.HasValue ? DateTimeOffset.UtcNow.AddSeconds(maxSeconds.Value) : (DateTimeOffset?)null;
                int totalProcessed = 0, totalWaiting = 0, totalSkipped = 0, totalErrors = 0, scans = 0;
                while (!linkedCts.IsCancellationRequested)
                {
                    if (Interlocked.Exchange(ref watcherError, 0) == 1)
                    {
                        watcher?.Dispose();
                        Directory.CreateDirectory(exchangeDir);
                        watcher = CreateWatcher(exchangeDir, SignalWakeup);
                        AppendLog(logPath, new JsonObject
                        {
                            ["event"] = "watcher_recovered",
                            ["at_utc"] = DateTimeOffset.UtcNow.ToString("O")
                        });
                    }

                    Interlocked.Exchange(ref dirty, 0);
                    var (scan, earliestRetryAt) = await ScanOnceAsync(catalog, dataRoot, remote, branch, exchangeDir, allowedBots, logPath, launch, openclawAgent, isWatchMode: true, retryDelays);
                    scans++;
                    totalProcessed += scan["processed"]!.GetValue<int>();
                    totalWaiting += scan["waiting"]!.GetValue<int>();
                    totalSkipped += scan["skipped"]!.GetValue<int>();
                    totalErrors += scan["errors"]!.GetValue<int>();

                    if (deadline.HasValue && DateTimeOffset.UtcNow >= deadline.Value) break;

                    if (Volatile.Read(ref dirty) == 1)
                    {
                        signal.Wait(0);
                        try { await Task.Delay(50, linkedCts.Token); }
                        catch (OperationCanceledException) { break; }
                        continue;
                    }

                    var waitTimeout = fallbackSeconds == 0
                        ? Timeout.InfiniteTimeSpan
                        : TimeSpan.FromSeconds(fallbackSeconds);
                    if (earliestRetryAt.HasValue)
                    {
                        var retryDelay = earliestRetryAt.Value - DateTimeOffset.UtcNow;
                        if (retryDelay <= TimeSpan.Zero)
                        {
                            try { await Task.Delay(10, linkedCts.Token); }
                            catch (OperationCanceledException) { break; }
                            continue;
                        }
                        if (waitTimeout == Timeout.InfiniteTimeSpan || retryDelay < waitTimeout)
                            waitTimeout = retryDelay;
                    }
                    if (deadline.HasValue)
                    {
                        var remaining = deadline.Value - DateTimeOffset.UtcNow;
                        if (remaining <= TimeSpan.Zero) break;
                        if (waitTimeout == Timeout.InfiniteTimeSpan || remaining < waitTimeout)
                            waitTimeout = remaining;
                    }

                    bool signaled;
                    try
                    {
                        signaled = await signal.WaitAsync(waitTimeout, linkedCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    if (signaled)
                    {
                        try { await Task.Delay(50, linkedCts.Token); }
                        catch (OperationCanceledException) { break; }
                    }
                    else if (deadline.HasValue && DateTimeOffset.UtcNow >= deadline.Value)
                    {
                        break;
                    }
                }
                return new JsonObject
                {
                    ["status"] = "ok",
                    ["mode"] = "watch",
                    ["scans"] = scans,
                    ["processed"] = totalProcessed,
                    ["waiting"] = totalWaiting,
                    ["skipped"] = totalSkipped,
                    ["errors"] = totalErrors
                };
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
                if (watcher is not null)
                {
                    watcher.EnableRaisingEvents = false;
                    watcher.Dispose();
                }
                signal.Dispose();
            }
        }
    }

    private static bool IsRelevantExchangeFile(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var file = Path.GetFileName(name);
        return string.Equals(file, "request.json", StringComparison.OrdinalIgnoreCase)
            || (file.StartsWith("result-", StringComparison.OrdinalIgnoreCase)
                && file.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
    }

    private static FileSystemWatcher CreateWatcher(string exchangeDir, Action<bool> onWakeup)
    {
        var watcher = new FileSystemWatcher(exchangeDir)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.DirectoryName
        };
        watcher.Created += (_, e) => { if (IsRelevantExchangeFile(e.Name)) onWakeup(false); };
        watcher.Changed += (_, e) => { if (IsRelevantExchangeFile(e.Name)) onWakeup(false); };
        watcher.Renamed += (_, e) => { if (IsRelevantExchangeFile(e.Name)) onWakeup(false); };
        watcher.Error += (_, _) => onWakeup(true);
        watcher.EnableRaisingEvents = true;
        return watcher;
    }

    private static HashSet<string> ParseAllowedBots(BotCatalog catalog, HashSet<string> supportedDotBots, string? raw)
    {
        if (raw is null)
        {
            if (supportedDotBots.Count == 0)
                throw new RuntimeFailure("usage", "No bots have allow_dot_exchange=true in the catalog.");
            return new HashSet<string>(supportedDotBots, StringComparer.Ordinal);
        }
        if (string.IsNullOrWhiteSpace(raw))
            throw new RuntimeFailure("usage", "Expected non-empty --bots list.");
        var bots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in raw.Split(',', StringSplitOptions.TrimEntries))
        {
            if (string.IsNullOrEmpty(part))
                throw new RuntimeFailure("usage", "Empty bot entry in --bots.");
            _ = catalog.GetBot(part);
            if (!supportedDotBots.Contains(part))
                throw new RuntimeFailure("usage", $"Bot '{part}' is not supported by dot-exchange; allowed: {string.Join(", ", supportedDotBots.OrderBy(b => b, StringComparer.Ordinal))}");
            bots.Add(part);
        }
        return bots;
    }

    private static bool IsRecoverableTransientPhase(string? phase) =>
        phase is "publishing" or "turn_committed" or "ready" or "preparing" or "waiting";

    private static bool IsTransientGitFailure(string errorCode, Outreach.EventSnapshot? snapshot) =>
        errorCode is "publication_blocked" or "git" && IsRecoverableTransientPhase(snapshot?.Phase);

    private static bool IsRetryableErrorResponse(JsonObject? response)
    {
        if (response is null) return false;
        if (response["retryable"] is JsonValue rv && rv.TryGetValue<bool>(out var retryable))
            return retryable;
        var errorCode = JsonHelp.OptionalString(response, "error_code");
        var phase = JsonHelp.OptionalString(response, "outreach_phase");
        return errorCode is "publication_blocked" or "git" && IsRecoverableTransientPhase(phase);
    }

    private static bool ShouldRetryErrorResponse(JsonObject? response, bool isWatchMode)
    {
        if (!IsRetryableErrorResponse(response)) return false;
        if (isWatchMode && response?["watch_retries_exhausted"] is JsonValue wv && wv.TryGetValue<bool>(out var exhausted) && exhausted)
            return false;
        return true;
    }

    private static async Task<(JsonObject Summary, DateTimeOffset? EarliestRetryAtUtc)> ScanOnceAsync(
        BotCatalog catalog,
        string dataRoot,
        string remote,
        string branch,
        string exchangeDir,
        HashSet<string> allowedBots,
        string logPath,
        Func<string, Task<AgentRun>>? launch,
        string? openclawAgent,
        bool isWatchMode,
        IReadOnlyList<int> watchRetryDelaysMs)
    {
        int processed = 0, waiting = 0, skipped = 0, errors = 0;
        DateTimeOffset? earliestRetryAt = null;
        foreach (var reqDir in Directory.EnumerateDirectories(exchangeDir).OrderBy(p => p, StringComparer.Ordinal))
        {
            var scan = await ProcessDirectoryAsync(catalog, reqDir, dataRoot, remote, branch, allowedBots, logPath, launch, openclawAgent, isWatchMode, watchRetryDelaysMs);
            if (scan.NextRetryAtUtc is DateTimeOffset retryAt && (!earliestRetryAt.HasValue || retryAt < earliestRetryAt.Value))
                earliestRetryAt = retryAt;
            switch (scan.Outcome)
            {
                case DirectoryOutcome.Processed: processed++; break;
                case DirectoryOutcome.Waiting: waiting++; break;
                case DirectoryOutcome.Skipped: skipped++; break;
                case DirectoryOutcome.Error: errors++; break;
            }
        }
        return (new JsonObject
        {
            ["processed"] = processed,
            ["waiting"] = waiting,
            ["skipped"] = skipped,
            ["errors"] = errors
        }, earliestRetryAt);
    }

    private enum DirectoryOutcome { Processed, Waiting, Skipped, Error }

    private static async Task<DirectoryScanResult> ProcessDirectoryAsync(
        BotCatalog catalog,
        string reqDir,
        string dataRoot,
        string remote,
        string branch,
        HashSet<string> allowedBots,
        string logPath,
        Func<string, Task<AgentRun>>? launch,
        string? openclawAgent,
        bool isWatchMode,
        IReadOnlyList<int> watchRetryDelaysMs)
    {
        var reqKey = Path.GetFileName(reqDir);
        var requestPath = Path.Combine(reqDir, "request.json");
        if (!File.Exists(requestPath)) return new(DirectoryOutcome.Skipped, null);

        var responsePath = Path.Combine(reqDir, "response.json");
        string? existingState = null;
        JsonObject? existingResponse = null;
        if (File.Exists(responsePath))
        {
            try
            {
                existingResponse = JsonHelp.ParseObject(File.ReadAllText(responsePath));
                existingState = existingResponse["state"]?.GetValue<string>();
            }
            catch (Exception)
            {
                existingState = "corrupted";
            }
        }

        if (existingState == "finished") return new(DirectoryOutcome.Skipped, null);
        if (existingState == "error" && !ShouldRetryErrorResponse(existingResponse, isWatchMode))
            return new(DirectoryOutcome.Skipped, null);
        if (isWatchMode && existingState == "processing"
            && existingResponse?["retryable"] is JsonValue retryFlag && retryFlag.TryGetValue<bool>(out var retrying) && retrying
            && existingResponse["next_retry_at_utc"]?.GetValue<string>() is string scheduledRaw
            && DateTimeOffset.TryParse(scheduledRaw, out var scheduledAt)
            && DateTimeOffset.UtcNow < scheduledAt)
        {
            return new(DirectoryOutcome.Waiting, scheduledAt);
        }

        var previousRetries = existingResponse?["retry_count"] is JsonValue rc && rc.TryGetValue<int>(out var n) && n > 0 ? n : 0;

        if (existingState is "execute" or "waiting" && existingResponse is not null)
        {
            var existingOpId = existingResponse["operation_id"]?.GetValue<string>();
            var existingResultFile = existingResponse["result_file"]?.GetValue<string>()
                ?? (existingOpId is not null ? $"result-{existingOpId}.json" : null);
            if (!string.IsNullOrWhiteSpace(existingResultFile))
            {
                try
                {
                    var existingResultPath = PathSafety.Combine(reqDir, existingResultFile);
                    if (!File.Exists(existingResultPath)) return new(DirectoryOutcome.Waiting, null);
                }
                catch (RuntimeFailure ex)
                {
                    WriteError(responsePath, logPath, reqKey, "validate", ex.Code, ex.Message, null);
                    return new(DirectoryOutcome.Error, null);
                }
            }
        }

        string bot, trigger, eventKey, text;
        string? replyTo, timeoutStr = null;
        var requestReceivedAtUtc = ReadRequestReceivedAt(requestPath) ?? DateTimeOffset.UtcNow.ToString("O");
        try
        {
            JsonObject req;
            try { req = JsonHelp.ParseObject(File.ReadAllText(requestPath)); }
            catch (Exception ex) { throw new RuntimeFailure("invalid_request", "Malformed request.json: " + ex.Message); }

            string NeedReq(string name)
            {
                try { return JsonHelp.RequiredString(req, name); }
                catch (RuntimeFailure ex) { throw new RuntimeFailure("invalid_request", ex.Message); }
            }

            bot = NeedReq("bot");
            trigger = NeedReq("trigger");
            eventKey = NeedReq("event");
            text = NeedReq("text");
            if (trigger is not ("chat" or "routine"))
                throw new RuntimeFailure("invalid_request", "Expected trigger 'chat' or 'routine'.");

            try { replyTo = JsonHelp.OptionalString(req, "reply_to"); }
            catch (RuntimeFailure ex) { throw new RuntimeFailure("invalid_request", ex.Message); }
            if (string.IsNullOrWhiteSpace(replyTo)) replyTo = null;


            if (req.TryGetPropertyValue("timeout_seconds", out var timeoutNode) && timeoutNode is not null)
            {
                if (timeoutNode is not JsonValue tv || !tv.TryGetValue<int>(out var seconds) || seconds < 1)
                    throw new RuntimeFailure("invalid_request", "Expected positive integer timeout_seconds.");
                timeoutStr = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        catch (RuntimeFailure ex)
        {
            WriteError(responsePath, logPath, reqKey, "validate", ex.Code, ex.Message, null);
            return new(DirectoryOutcome.Error, null);
        }

        if (!allowedBots.Contains(bot))
        {
            WriteError(responsePath, logPath, reqKey, "validate", "bot_not_allowed",
                $"Bot '{bot}' is not permitted on dot-exchange.", null);
            return new(DirectoryOutcome.Error, null);
        }

        var currentStage = "validate";
        try
        {
            var snapshot = Outreach.InspectEvent(dataRoot, remote, branch, bot, eventKey);
            if (snapshot.Phase != "new")
            {
                if (!string.Equals(snapshot.Trigger, trigger, StringComparison.Ordinal) ||
                    !string.Equals(snapshot.ReplyTo, replyTo, StringComparison.Ordinal) ||
                    !string.Equals(snapshot.InputText, text, StringComparison.Ordinal))
                {
                    WriteError(responsePath, logPath, reqKey, "validate", "event_conflict",
                        "Event already contains a different input, trigger, or reply_to.", snapshot);
                    return new(DirectoryOutcome.Error, null);
                }
            }

            var intakeInputPath = Path.Combine(reqDir, "intake-input.txt");
            if (!File.Exists(intakeInputPath) || File.ReadAllText(intakeInputPath) != text)
                WriteTextAtomic(intakeInputPath, text);

            var commonFlags = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["data-root"] = dataRoot,
                ["remote"] = remote,
                ["branch"] = branch,
                ["bot"] = bot,
                ["event"] = eventKey
            };
            var agentPlan = catalog.GetBot(bot).AgentPlan;
            var startFlags = new Dictionary<string, string>(commonFlags, StringComparer.Ordinal)
            {
                ["trigger"] = trigger,
                ["text-file"] = intakeInputPath,
                ["request-received-at-utc"] = requestReceivedAtUtc
            };
            if (snapshot.Phase == "new") startFlags["backend"] = agentPlan?.Primary.Provider ?? "openclaw";
            if (snapshot.Phase == "new" && agentPlan is not null)
            {
                startFlags["model"] = agentPlan.Primary.Model ?? "";
                startFlags["reasoning-effort"] = agentPlan.Primary.ReasoningEffort ?? "";
                startFlags["fallback-backend"] = agentPlan.Secondary?.Provider ?? "";
                startFlags["fallback-model"] = agentPlan.Secondary?.Model ?? "";
                startFlags["fallback-reasoning-effort"] = agentPlan.Secondary?.ReasoningEffort ?? "";
            }
            if (replyTo is not null) startFlags["reply-to"] = replyTo;
            if (timeoutStr is not null) startFlags["timeout-seconds"] = timeoutStr;
            if (agentPlan is null && openclawAgent is not null) startFlags["openclaw-agent"] = openclawAgent;

            JsonObject response;
            switch (snapshot.Phase)
            {
                case "finished":
                    response = BuildFinished(snapshot);
                    WriteResponseAtomic(responsePath, logPath, reqKey, response);
                    return new(DirectoryOutcome.Processed, null);

                case "agent_failed":
                {
                    currentStage = "recover";
                    var failureCode = snapshot.AgentFailureCode ?? snapshot.Phase;
                    var failureMessage = failureCode switch
                    {
                        "quota_exhausted" => "The selected CLI reported an explicit usage-limit rejection before work; no further fallback was available.",
                        "agent_timeout" => "The selected CLI invocation timed out and was not retried.",
                        _ => "The selected CLI failed; no automatic retry was attempted."
                    };
                    WriteError(responsePath, logPath, reqKey, "recover", failureCode, failureMessage, snapshot);
                    return new(DirectoryOutcome.Error, null);
                }

                case "duplicate_limit":
                case "decision_missing":
                case "interrupted_judgment":
                    currentStage = "recover";
                    WriteError(responsePath, logPath, reqKey, "recover", snapshot.Phase,
                        $"Event stopped in Outreach phase '{snapshot.Phase}'.", snapshot);
                    return new(DirectoryOutcome.Error, null);

                case "judging":
                    currentStage = "recover";
                    WriteError(responsePath, logPath, reqKey, "recover", "interrupted_judgment",
                        "Event stopped in uncommitted Outreach judging phase.", snapshot);
                    return new(DirectoryOutcome.Error, null);

                case "waiting":
                {
                    var opId = snapshot.OperationId ?? throw new RuntimeFailure("invalid_state", "Waiting event has no operation_id.");
                    var resultFile = $"result-{opId}.json";
                    var startedFile = $"started-{opId}.json";
                    var resultPath = PathSafety.Combine(reqDir, resultFile);
                    var startedPath = PathSafety.Combine(reqDir, startedFile);

                    if (File.Exists(resultPath))
                    {
                        if (!File.Exists(startedPath))
                        {
                            WriteError(responsePath, logPath, reqKey, "result", "missing_started_marker",
                                "Cannot accept result before started marker exists: " + startedFile, snapshot);
                            return new(DirectoryOutcome.Error, null);
                        }
                        currentStage = "result";
                        WriteProcessing(responsePath, snapshot.EventId, "result", snapshot.Step, opId);
                        var res = await Outreach.RunAsync("result", WithFlag(commonFlags, "result-file", resultPath), launch, catalog);
                        var after = Outreach.InspectEvent(dataRoot, remote, branch, bot, eventKey);
                        response = FromOutreachResult(res, after);
                        WriteResponseAtomic(responsePath, logPath, reqKey, response);
                        return new(DirectoryOutcome.Processed, null);
                    }

                    if (File.Exists(startedPath))
                    {
                        currentStage = "recover";
                        response = new JsonObject
                        {
                            ["state"] = "waiting",
                            ["event_id"] = snapshot.EventId,
                            ["step"] = snapshot.Step,
                            ["operation_id"] = opId,
                            ["operation"] = null,
                            ["result_file"] = resultFile,
                            ["started_file"] = startedFile,
                            ["updated_at_utc"] = DateTimeOffset.UtcNow.ToString("O")
                        };
                        WriteResponseAtomic(responsePath, logPath, reqKey, response);
                        return new(DirectoryOutcome.Waiting, null);
                    }

                    if (existingState == "processing")
                    {
                        currentStage = "recover";
                        response = BuildExecute(snapshot.EventId, snapshot.Step, opId, snapshot.Operation);
                        WriteResponseAtomic(responsePath, logPath, reqKey, response);
                        return new(DirectoryOutcome.Processed, null);
                    }

                    WriteError(responsePath, logPath, reqKey, "validate", "handoff_already_issued",
                        "Operation was already handed off for this event.", snapshot);
                    return new(DirectoryOutcome.Error, null);
                }

                case "new":
                case "preparing":
                case "turn_committed":
                {
                    currentStage = snapshot.Phase == "turn_committed" ? "recover" : "start";
                    WriteProcessing(responsePath, snapshot.EventId, currentStage, snapshot.Step, snapshot.OperationId);
                    var res = await Outreach.RunAsync("start", startFlags, launch, catalog);
                    var after = Outreach.InspectEvent(dataRoot, remote, branch, bot, eventKey);
                    response = FromOutreachResult(res, after);
                    WriteResponseAtomic(responsePath, logPath, reqKey, response);
                    return new(DirectoryOutcome.Processed, null);
                }

                case "publishing":
                {
                    currentStage = "publish";
                    WriteProcessing(responsePath, snapshot.EventId, "publish", snapshot.Step, snapshot.OperationId);
                    var pub = await Outreach.RunAsync("publish", commonFlags, launch, catalog);
                    if (pub["status"]?.ToString() == "ready")
                    {
                        currentStage = "recover";
                        var cont = await Outreach.RunAsync("start", startFlags, launch, catalog);
                        var afterReady = Outreach.InspectEvent(dataRoot, remote, branch, bot, eventKey);
                        response = FromOutreachResult(cont, afterReady);
                    }
                    else
                    {
                        var afterPub = Outreach.InspectEvent(dataRoot, remote, branch, bot, eventKey);
                        response = FromOutreachResult(pub, afterPub);
                    }
                    WriteResponseAtomic(responsePath, logPath, reqKey, response);
                    return new(DirectoryOutcome.Processed, null);
                }

                case "ready":
                {
                    currentStage = "recover";
                    WriteProcessing(responsePath, snapshot.EventId, "recover", snapshot.Step, snapshot.OperationId);
                    var cont = await Outreach.RunAsync("start", startFlags, launch, catalog);
                    var after = Outreach.InspectEvent(dataRoot, remote, branch, bot, eventKey);
                    response = FromOutreachResult(cont, after);
                    WriteResponseAtomic(responsePath, logPath, reqKey, response);
                    return new(DirectoryOutcome.Processed, null);
                }

                default:
                    throw new RuntimeFailure("invalid_state", "Unsupported Outreach phase: " + snapshot.Phase);
            }
        }
        catch (Exception ex)
        {
            Outreach.EventSnapshot? afterFailure = null;
            try { afterFailure = Outreach.InspectEvent(dataRoot, remote, branch, bot, eventKey); }
            catch (Exception) { }

            var errorCode = ex is RuntimeFailure rf ? rf.Code : "host_error";
            var transient = IsTransientGitFailure(errorCode, afterFailure);
            var retryCount = transient ? previousRetries + 1 : 0;
            if (transient && isWatchMode && previousRetries < watchRetryDelaysMs.Count && afterFailure is not null)
            {
                var nextRetryAt = DateTimeOffset.UtcNow.AddMilliseconds(watchRetryDelaysMs[previousRetries]);
                WriteTransientRetryProcessing(responsePath, logPath, reqKey, afterFailure, currentStage + "_retry",
                    errorCode, ex.Message, retryCount, nextRetryAt);
                return new(DirectoryOutcome.Waiting, nextRetryAt);
            }

            var watchExhausted = transient && isWatchMode && previousRetries >= watchRetryDelaysMs.Count;
            WriteError(responsePath, logPath, reqKey, currentStage, errorCode, ex.Message, afterFailure,
                retryable: transient, retryCount: retryCount, watchRetriesExhausted: watchExhausted);
            return new(DirectoryOutcome.Error, null);
        }
    }

    private static Dictionary<string, string> WithFlag(Dictionary<string, string> source, string key, string value) =>
        new(source, StringComparer.Ordinal) { [key] = value };

    private static JsonObject FromOutreachResult(JsonObject result, Outreach.EventSnapshot snapshot)
    {
        var status = result["status"]?.GetValue<string>();
        if (status == "execute")
        {
            var opId = JsonHelp.RequiredString(result, "operation_id");
            return BuildExecute(snapshot.EventId, snapshot.Step, opId, result["operation"] as JsonObject);
        }
        if (status == "finished")
        {
            var outcome = result["outcome"]?.GetValue<string>() ?? snapshot.Outcome;
            return BuildFinished(snapshot with { Outcome = outcome });
        }
        throw new RuntimeFailure("unexpected_status", "Unexpected Outreach response status: " + (status ?? "(null)"));
    }

    private static JsonObject BuildExecute(string eventId, int step, string opId, JsonObject? operation) => new()
    {
        ["state"] = "execute",
        ["event_id"] = eventId,
        ["step"] = step,
        ["operation_id"] = opId,
        ["operation"] = operation?.DeepClone(),
        ["result_file"] = $"result-{opId}.json",
        ["started_file"] = $"started-{opId}.json",
        ["updated_at_utc"] = DateTimeOffset.UtcNow.ToString("O")
    };

    private static JsonObject BuildFinished(Outreach.EventSnapshot snapshot)
    {
        var response = new JsonObject
        {
            ["state"] = "finished",
            ["event_id"] = snapshot.EventId,
            ["step"] = snapshot.Step,
            ["outcome"] = snapshot.Outcome,
            ["last_operation_id"] = snapshot.OperationId,
            ["delivery_status"] = snapshot.DeliveryStatus,
            ["delivery_reference"] = snapshot.DeliveryReference,
            ["updated_at_utc"] = DateTimeOffset.UtcNow.ToString("O")
        };
        AddRuntimeMetadata(response, snapshot);
        return response;
    }

    // received_at_utc is report-only metadata; an unusable value or type falls back to the request file time.
    private static string? ReadRequestReceivedAt(string requestPath)
    {
        if (!File.Exists(requestPath)) return null;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(requestPath)) is JsonObject req
                && req["received_at_utc"] is JsonValue value && value.TryGetValue<string>(out var raw)
                && Regex.IsMatch(raw, @"(?:[zZ]|[+-]\d{2}:\d{2})\z")
                && DateTimeOffset.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var parsed))
                return parsed.ToUniversalTime().ToString("O");
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException) { }
        return new DateTimeOffset(File.GetCreationTimeUtc(requestPath), TimeSpan.Zero).ToString("O");
    }

    private static void FillMissingReceivedAt(JsonObject response, string responsePath)
    {
        if (response["received_at_utc"] is not null) return;
        var receivedAt = ReadRequestReceivedAt(Path.Combine(Path.GetDirectoryName(responsePath)!, "request.json"));
        if (receivedAt is not null) response["received_at_utc"] = receivedAt;
    }

    private static void AddRuntimeMetadata(JsonObject response, Outreach.EventSnapshot snapshot)
    {
        response["received_at_utc"] = snapshot.RequestReceivedAtUtc;
        response["primary_provider"] = snapshot.PrimaryBackend ?? snapshot.Backend;
        response["primary_model"] = snapshot.PrimaryModel;
        response["primary_reasoning_effort"] = snapshot.PrimaryReasoningEffort;
        response["selected_provider"] = snapshot.Backend;
        response["selected_model"] = snapshot.Model;
        response["reasoning_effort"] = snapshot.ReasoningEffort;
        response["fallback_reason"] = snapshot.FallbackReason;
        response["agent_failure_code"] = snapshot.AgentFailureCode;
        response["runtime_turn_committed"] = snapshot.RuntimeTurnCommitted;
        response["external_effects"] = snapshot.ExternalEffects.DeepClone();
    }

    private static void WriteProcessing(string responsePath, string eventId, string stage, int step, string? operationId)
    {
        var json = new JsonObject
        {
            ["state"] = "processing",
            ["event_id"] = eventId,
            ["stage"] = stage,
            ["step"] = step,
            ["operation_id"] = operationId is null ? null : JsonValue.Create(operationId),
            ["updated_at_utc"] = DateTimeOffset.UtcNow.ToString("O")
        };
        WriteTextAtomic(responsePath, JsonHelp.Write(json));
    }

    private static void WriteResponseAtomic(string responsePath, string logPath, string reqKey, JsonObject response)
    {
        FillMissingReceivedAt(response, responsePath);
        WriteTextAtomic(responsePath, JsonHelp.Write(response));
        AppendLog(logPath, new JsonObject
        {
            ["event"] = "response_written",
            ["req_key"] = reqKey,
            ["state"] = response["state"]?.DeepClone(),
            ["event_id"] = response["event_id"]?.DeepClone(),
            ["step"] = response["step"]?.DeepClone(),
            ["operation_id"] = response["operation_id"]?.DeepClone(),
            ["outcome"] = response["outcome"]?.DeepClone(),
            ["delivery_status"] = response["delivery_status"]?.DeepClone(),
            ["at_utc"] = DateTimeOffset.UtcNow.ToString("O")
        });
    }

    private static void WriteTransientRetryProcessing(
        string responsePath,
        string logPath,
        string reqKey,
        Outreach.EventSnapshot snapshot,
        string stage,
        string errorCode,
        string errorMessage,
        int retryCount,
        DateTimeOffset nextRetryAtUtc)
    {
        var json = new JsonObject
        {
            ["state"] = "processing",
            ["event_id"] = snapshot.EventId,
            ["stage"] = stage,
            ["step"] = snapshot.Step,
            ["operation_id"] = snapshot.OperationId is null ? null : JsonValue.Create(snapshot.OperationId),
            ["retryable"] = true,
            ["retry_count"] = retryCount,
            ["last_error_code"] = errorCode,
            ["last_error_message"] = errorMessage,
            ["outreach_phase"] = snapshot.Phase,
            ["next_retry_at_utc"] = nextRetryAtUtc.ToString("O"),
            ["updated_at_utc"] = DateTimeOffset.UtcNow.ToString("O")
        };
        WriteTextAtomic(responsePath, JsonHelp.Write(json));
        AppendLog(logPath, new JsonObject
        {
            ["event"] = "directory_transient_retry",
            ["req_key"] = reqKey,
            ["stage"] = stage,
            ["error_code"] = errorCode,
            ["error_message"] = errorMessage,
            ["outreach_phase"] = snapshot.Phase,
            ["retry_count"] = retryCount,
            ["next_retry_at_utc"] = nextRetryAtUtc.ToString("O"),
            ["at_utc"] = DateTimeOffset.UtcNow.ToString("O")
        });
    }

    private static void WriteError(
        string responsePath,
        string logPath,
        string reqKey,
        string stage,
        string errorCode,
        string errorMessage,
        Outreach.EventSnapshot? snapshot,
        bool retryable = false,
        int retryCount = 0,
        bool watchRetriesExhausted = false)
    {
        var json = new JsonObject
        {
            ["state"] = "error",
            ["stage"] = stage,
            ["error_code"] = errorCode,
            ["error_message"] = errorMessage,
            ["retryable"] = retryable,
            ["event_id"] = snapshot is null ? null : JsonValue.Create(snapshot.EventId),
            ["outreach_phase"] = snapshot is null ? null : JsonValue.Create(snapshot.Phase),
            ["step"] = snapshot is null ? null : JsonValue.Create(snapshot.Step),
            ["operation_id"] = snapshot?.OperationId is null ? null : JsonValue.Create(snapshot.OperationId),
            ["gateway_session_key"] = snapshot?.GatewaySessionKey is null ? null : JsonValue.Create(snapshot.GatewaySessionKey),
            ["updated_at_utc"] = DateTimeOffset.UtcNow.ToString("O")
        };
        if (snapshot is not null)
        {
            AddRuntimeMetadata(json, snapshot);
            json["delivery_status"] = snapshot.DeliveryStatus;
        }
        FillMissingReceivedAt(json, responsePath);
        if (retryCount > 0)
            json["retry_count"] = retryCount;
        if (watchRetriesExhausted)
            json["watch_retries_exhausted"] = true;
        WriteTextAtomic(responsePath, JsonHelp.Write(json));
        AppendLog(logPath, new JsonObject
        {
            ["event"] = "directory_error",
            ["req_key"] = reqKey,
            ["stage"] = stage,
            ["error_code"] = errorCode,
            ["error_message"] = errorMessage,
            ["retryable"] = retryable,
            ["retry_count"] = retryCount,
            ["watch_retries_exhausted"] = watchRetriesExhausted,
            ["outreach_phase"] = snapshot?.Phase,
            ["at_utc"] = DateTimeOffset.UtcNow.ToString("O")
        });
    }

    private static void WriteTextAtomic(string targetPath, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        var tempPath = targetPath + ".tmp";
        File.WriteAllText(tempPath, content.Replace("\r\n", "\n", StringComparison.Ordinal), Utf8NoBom);
        File.Move(tempPath, targetPath, overwrite: true);
    }

    private static void AppendLog(string logPath, JsonObject entry)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        File.AppendAllText(logPath, entry.ToJsonString() + "\n", Utf8NoBom);
    }

    public static async Task SelfTestAsync()
    {
        await TestConfiguredAgentFallbackAndFailureReportingAsync();
        await TestTurnProtocolValidationAndRecoveryAsync();
        await TestTaskScheduledAndChatRoundTripAsync();
        await TestDigestScheduledChatAndDeliveryAsync();
        await TestBotCapAndErrorIsolationAsync();
        await TestRecoveryAndInFlightPreservationAsync();
    }

    private static async Task TestConfiguredAgentFallbackAndFailureReportingAsync()
    {
        await using var fx = await TestFixture.CreateAsync("agent-profile");
        const string bot = "profile-advisor";
        var profile = BotCatalog.Load(fx.CatalogPath).GetBot(bot).AgentPlan!;
        Expect(AgentAdapter.BuildConfiguredAgentArguments(profile.Primary, "C:\\agent-work")
                .SequenceEqual(["exec", "-C", "C:\\agent-work", "--json", "--ephemeral", "--model", "codex-test", "--effort", "high"]),
            "Codex CLI model/effort arguments were not built exactly");
        Expect(AgentAdapter.BuildConfiguredAgentArguments(profile.Secondary!, "C:\\agent-work")
                .SequenceEqual(["--output-format", "json", "--model", "copilot-test", "--reasoning-effort", "medium"]),
            "Copilot CLI model/effort arguments were not built exactly");

        var fallbackKey = fx.ReqKey(bot, "fallback-turn");
        var receivedAt = "2026-12-12T08:09:10.0000000+00:00";
        var untouchedKey = fx.ReqKey(bot, "not-selected");
        fx.WriteRequest(bot, "chat", "not-selected", "unrelated request");
        fx.WriteRequest(bot, "routine", "fallback-turn", "fallback test", receivedAtUtc: receivedAt);
        var scoped = new Dictionary<string, string>(fx.Flags) { ["request-key"] = fallbackKey };
        var launches = 0;
        await RunAsync(scoped, async round =>
        {
            launches++;
            var state = Outreach.InspectEvent(fx.DataRoot, fx.Remote, "main", bot, "fallback-turn");
            if (launches == 1)
            {
                Expect(state.Backend == "codex", "primary Codex provider was not selected");
                return new AgentRun(1, CodexQuotaStdout, CodexProgressStderr, false);
            }
            Expect(state.Backend == "github-copilot" && state.FallbackReason == "usage_limit_exceeded_before_work",
                "eligible usage-limit rejection did not select Copilot");
            return await fx.CommitOperationsAsync(round, "fallback path", new JsonArray(
                new JsonObject { ["capability_id"] = "notion-fetch", ["arguments"] = new JsonObject { ["target"] = "profile fallback" } }));
        });
        Expect(launches == 2 && fx.ReadResponse(fallbackKey)["state"]?.GetValue<string>() == "execute",
            "eligible quota rejection did not fall back exactly once");
        Expect(!File.Exists(Path.Combine(fx.ExchangeDir, untouchedKey, "response.json")),
            "single-request invocation processed another directory");
        File.Delete(Path.Combine(fx.ExchangeDir, untouchedKey, "request.json"));

        var execute = fx.ReadResponse(fallbackKey);
        fx.WriteStarted(fallbackKey, execute["started_file"]!.GetValue<string>(), execute["operation_id"]!.GetValue<string>(), "notion-fetch");
        fx.WriteResult(fallbackKey, execute["result_file"]!.GetValue<string>(), new JsonObject
        {
            ["operation_id"] = execute["operation_id"]!.DeepClone(),
            ["status"] = "succeeded",
            ["body"] = "verified"
        });
        await fx.ScanAsync(async round =>
        {
            launches++;
            Expect(Outreach.InspectEvent(fx.DataRoot, fx.Remote, "main", bot, "fallback-turn").Backend == "github-copilot",
                "continuation switched away from the selected fallback provider");
            return await fx.CommitCompleteAsync(round, "quiet", "continued on selected provider");
        });
        var completed = fx.ReadResponse(fallbackKey);
        Expect(launches == 3 && completed["state"]?.GetValue<string>() == "finished"
            && completed["primary_provider"]?.GetValue<string>() == "codex"
            && completed["primary_model"]?.GetValue<string>() == "codex-test"
            && completed["primary_reasoning_effort"]?.GetValue<string>() == "high"
            && completed["selected_provider"]?.GetValue<string>() == "github-copilot"
            && completed["selected_model"]?.GetValue<string>() == "copilot-test"
            && completed["reasoning_effort"]?.GetValue<string>() == "medium"
            && completed["fallback_reason"]?.GetValue<string>() == "usage_limit_exceeded_before_work"
            && completed["received_at_utc"]?.GetValue<string>() == receivedAt
            && completed["runtime_turn_committed"]?.GetValue<bool>() == true,
            "finished response omitted provider, fallback, timestamp, or commit metadata: " + completed.ToJsonString());

        foreach (var (eventKey, output) in new[]
        {
            ("no-fallback-generic", "{\"type\":\"turn.failed\",\"error\":{\"message\":\"temporary service error\"}}"),
            ("no-fallback-after-start", "{\"type\":\"item.started\",\"item\":{\"type\":\"command_execution\"}}\n" + CodexQuotaStdout)
        })
        {
            var key = fx.ReqKey(bot, eventKey);
            fx.WriteRequest(bot, "routine", eventKey, "no fallback", receivedAtUtc: receivedAt);
            var count = 0;
            await fx.ScanAsync(_ =>
            {
                count++;
                return Task.FromResult(new AgentRun(1, output, "", false));
            });
            var failed = fx.ReadResponse(key);
            Expect(count == 1 && failed["state"]?.GetValue<string>() == "error"
                && failed["error_code"]?.GetValue<string>() == "agent_failed"
                && failed["selected_provider"]?.GetValue<string>() == "codex"
                && failed["runtime_turn_committed"]?.GetValue<bool>() == false
                && failed["received_at_utc"]?.GetValue<string>() == receivedAt,
                "generic or post-start failure incorrectly fell back or omitted report metadata: " + failed.ToJsonString());
        }

        var looseTimeKey = fx.ReqKey(bot, "loose-received-at");
        fx.WriteRequest(bot, "routine", "loose-received-at", "offsetless timestamp", receivedAtUtc: "2026-12-12T08:09:10");
        await fx.ScanAsync(round => fx.CommitCompleteAsync(round, "quiet", "processed despite report-only timestamp"));
        var looseTime = fx.ReadResponse(looseTimeKey);
        Expect(looseTime["state"]?.GetValue<string>() == "finished"
            && looseTime["received_at_utc"]?.GetValue<string>() is { Length: > 0 } fallbackTime && fallbackTime != "2026-12-12T08:09:10",
            "unusable report-only received_at_utc blocked the request: " + looseTime.ToJsonString());

        var numericTimeKey = fx.ReqKey(bot, "numeric-received-at");
        WriteTextAtomic(Path.Combine(fx.ExchangeDir, numericTimeKey, "request.json"), new JsonObject
        {
            ["bot"] = bot, ["trigger"] = "routine", ["event"] = "numeric-received-at", ["text"] = "numeric timestamp",
            ["received_at_utc"] = 1234
        }.ToJsonString());
        await fx.ScanAsync(round => fx.CommitCompleteAsync(round, "quiet", "processed despite numeric timestamp"));
        var numericTime = fx.ReadResponse(numericTimeKey);
        Expect(numericTime["state"]?.GetValue<string>() == "finished"
            && numericTime["received_at_utc"]?.GetValue<string>() is { Length: > 0 },
            "non-string report-only received_at_utc blocked the request: " + numericTime.ToJsonString());

        var committedKey = fx.ReqKey(bot, "committed-before-quota");
        fx.WriteRequest(bot, "routine", "committed-before-quota", "committed turn", receivedAtUtc: receivedAt);
        var committedLaunches = 0;
        await fx.ScanAsync(async round =>
        {
            committedLaunches++;
            await fx.CommitCompleteAsync(round, "quiet", "turn committed before wrapper error");
            return new AgentRun(1, CodexQuotaStdout, "", false);
        });
        Expect(committedLaunches == 1 && fx.ReadResponse(committedKey)["state"]?.GetValue<string>() == "finished",
            "committed turn was relaunched on secondary provider");

        var secondaryKey = fx.ReqKey(bot, "secondary-quota");
        fx.WriteRequest(bot, "routine", "secondary-quota", "secondary quota", receivedAtUtc: receivedAt);
        var secondaryLaunches = 0;
        await fx.ScanAsync(_ =>
        {
            secondaryLaunches++;
            var provider = Outreach.InspectEvent(fx.DataRoot, fx.Remote, "main", bot, "secondary-quota").Backend;
            return Task.FromResult(new AgentRun(1, provider == "codex" ? CodexQuotaStdout : CopilotQuotaStdout, "", false));
        });
        var secondaryFailed = fx.ReadResponse(secondaryKey);
        Expect(secondaryLaunches == 2 && secondaryFailed["error_code"]?.GetValue<string>() == "quota_exhausted"
            && secondaryFailed["selected_provider"]?.GetValue<string>() == "github-copilot"
            && secondaryFailed["primary_provider"]?.GetValue<string>() == "codex",
            "secondary provider quota rejection caused repeat fallback or lost provider metadata");

        Expect(!AgentAdapter.IsQuotaRejectedBeforeWork("codex", new AgentRun(1, "", "You've hit your usage limit.", false)),
            "quota wording in stderr was accepted as a fallback signal");
        Expect(!AgentAdapter.IsQuotaRejectedBeforeWork("codex", new AgentRun(0, CodexQuotaStdout, "", false)),
            "successful exit was treated as quota rejection");
        Expect(!AgentAdapter.IsQuotaRejectedBeforeWork("github-copilot", new AgentRun(1,
            "{\"type\":\"session.error\",\"data\":{\"errorType\":\"rate_limit\",\"message\":\"slow down\"}}", "", false)),
            "Copilot rate_limit was treated as quota rejection");
        Expect(!AgentAdapter.IsQuotaRejectedBeforeWork("github-copilot", new AgentRun(1,
            "{\"type\":\"tool.execution_start\",\"data\":{}}\n" + CopilotQuotaStdout, "", false)),
            "Copilot quota after tool start was treated as pre-work rejection");
        Expect(!AgentAdapter.IsQuotaRejectedBeforeWork("codex", new AgentRun(1,
            "{\"type\":\"turn.failed\",\"error\":{\"code\":\"rate_limit_exceeded\"}}", "", false)),
            "generic rate limit code was treated as quota rejection");
        Expect(!AgentAdapter.IsQuotaRejectedBeforeWork("codex", new AgentRun(1,
            "{\"type\":\"thread.started\",\"message\":\"usage_limit_exceeded\",\"code\":\"usage_limit_exceeded\"}", "", false)),
            "non-error event was treated as an explicit quota rejection");
        Expect(!AgentAdapter.IsQuotaRejectedBeforeWork("codex", new AgentRun(1, CodexQuotaStdout, "", true)),
            "timed-out invocation was treated as quota rejection");
    }

    // Shapes follow codex-rs/exec ThreadEvent JSONL and Copilot SDK session.error ErrorData.
    private const string CodexQuotaStdout =
        "{\"type\":\"thread.started\",\"thread_id\":\"t\"}\n{\"type\":\"turn.started\"}\n"
        + "{\"type\":\"error\",\"message\":\"You\u2019ve hit your usage limit. Try again later.\"}\n"
        + "{\"type\":\"turn.failed\",\"error\":{\"message\":\"You\u2019ve hit your usage limit. Try again later.\"}}";
    private const string CodexProgressStderr = "Reading prompt from stdin...";
    private const string CopilotQuotaStdout =
        "{\"type\":\"session.error\",\"data\":{\"errorType\":\"quota\",\"message\":\"Quota exceeded\",\"statusCode\":402}}";

    private static async Task TestTurnProtocolValidationAndRecoveryAsync()
    {
        await using var fx = await TestFixture.CreateAsync("protocol");

        // 1. memory_forbidden leaves turn uncommitted so the agent can clean up and retry complete in the same turn.
        const string bot = "digest-advisor", evForbidden = "forbidden-1";
        var fKey = fx.ReqKey(bot, evForbidden);
        fx.WriteRequest(bot, "chat", evForbidden, "記憶権限テスト");
        await fx.ScanAsync(async r =>
        {
            var workspace = Path.Combine(Path.GetDirectoryName(r)!, "workspace");
            var junkPath = Path.Combine(workspace, "junk-in-workspace.txt");
            File.WriteAllText(junkPath, "should not be in workspace", Utf8NoBom);
            var err = await ThrowsAsync(() => fx.CommitCompleteAsync(r, "quiet", "不正編集テスト"));
            Expect(err.Code == "memory_forbidden", "expected memory_forbidden for untracked file");
            File.Delete(junkPath);
            await fx.CommitCompleteAsync(r, "quiet", "片付け後完了");
            return new AgentRun(0, "", "", false);
        });
        Expect(fx.ReadResponse(fKey)["state"]?.ToString() == "finished"
            && fx.ReadResponse(fKey)["outcome"]?.ToString() == "quiet", "in-turn recovery after memory_forbidden failed");

        // 2. Exiting 0 without calling complete/request-operations -> decision_missing.
        const string evMissing = "missing-commit-1";
        var mKey = fx.ReqKey(bot, evMissing);
        fx.WriteRequest(bot, "routine", evMissing, "未確定終了");
        await fx.ScanAsync(_ => Task.FromResult(new AgentRun(0, "", "", false)));
        var mErr = fx.ReadResponse(mKey);
        Expect(mErr["state"]?.ToString() == "error" && mErr["error_code"]?.ToString() == "decision",
            "expected decision missing error: " + mErr.ToJsonString());

        // 3. CLI wrapper timeout after turn was already committed -> still finishes cleanly.
        const string evTimeout = "committed-then-timeout";
        var tKey = fx.ReqKey(bot, evTimeout);
        fx.WriteRequest(bot, "routine", evTimeout, "確定後タイムアウト");
        await fx.ScanAsync(async r =>
        {
            await fx.CommitCompleteAsync(r, "quiet", "CLI完了済み");
            return new AgentRun(-1, "", "wrapper timed out after commit", true);
        });
        var tDone = fx.ReadResponse(tKey);
        Expect(tDone["state"]?.ToString() == "finished" && tDone["outcome"]?.ToString() == "quiet",
            "committed turn lost on wrapper timeout: " + tDone.ToJsonString());

        // 4. native-reply unavailable terminates directly without re-launching OpenClaw.
        const string evReplyUnavail = "reply-unavailable";
        var uKey = fx.ReqKey(bot, evReplyUnavail);
        fx.WriteRequest(bot, "routine", evReplyUnavail, "返信不可テスト");
        await fx.ScanAsync(r => fx.CommitOperationsAsync(r, "案内",
            new JsonArray(new JsonObject { ["capability_id"] = "native-reply", ["arguments"] = new JsonObject { ["body"] = "案内文" } })));
        var uExec = fx.ReadResponse(uKey);
        var uOpId = uExec["operation_id"]!.GetValue<string>();
        fx.WriteStarted(uKey, uExec["started_file"]!.GetValue<string>(), uOpId, "native-reply");
        fx.WriteResult(uKey, uExec["result_file"]!.GetValue<string>(), new JsonObject { ["operation_id"] = uOpId, ["status"] = "unavailable", ["detail"] = "delivery failed" });
        await fx.ScanAsync(_ => throw new InvalidOperationException("model re-launched after unavailable native-reply"));
        var uDone = fx.ReadResponse(uKey);
        Expect(uDone["state"]?.ToString() == "finished" && uDone["delivery_status"]?.ToString() == "unavailable",
            "unavailable native-reply did not finish directly: " + uDone.ToJsonString());
    }

    private static async Task TestTaskScheduledAndChatRoundTripAsync()
    {
        await using var fx = await TestFixture.CreateAsync("task");
        var schedKey = fx.ReqKey("task-advisor", "sched-task-1");
        fx.WriteRequest("task-advisor", "routine", "sched-task-1", "プロジェクトAの定期判断");

        var round = 0;
        string? turn1Session = null;
        var scan1 = await fx.ScanAsync(async r =>
        {
            round++;
            turn1Session = fx.InspectSessionKey("task-advisor", "sched-task-1");
            await fx.CommitOperationsAsync(r, "進捗確認",
                new JsonArray(new JsonObject { ["capability_id"] = "notion-fetch", ["arguments"] = new JsonObject { ["target"] = "プロジェクトA" } }));
            return new AgentRun(0, "", "", false);
        });
        Expect(scan1["processed"]!.GetValue<int>() == 1, "task scan1 processed mismatch");

        var resp1 = fx.ReadResponse(schedKey);
        Expect(resp1["state"]?.GetValue<string>() == "execute", "expected execute for notion-fetch");
        var opId1 = resp1["operation_id"]!.GetValue<string>();
        Expect(resp1["result_file"]?.GetValue<string>() == $"result-{opId1}.json", "result_file mismatch");
        Expect(resp1["started_file"]?.GetValue<string>() == $"started-{opId1}.json", "started_file mismatch");

        // Waiting scan while result does not exist yet must not invoke model.
        var scanWait = await fx.ScanAsync(_ => throw new InvalidOperationException("model invoked while waiting"));
        Expect(scanWait["waiting"]!.GetValue<int>() == 1, "expected waiting count 1");

        fx.WriteStarted(schedKey, resp1["started_file"]!.GetValue<string>(), opId1, "notion-fetch");
        fx.WriteResult(schedKey, resp1["result_file"]!.GetValue<string>(), new JsonObject
        {
            ["operation_id"] = opId1,
            ["status"] = "succeeded",
            ["body"] = "マイルストーン: 3/5"
        });

        var scan2 = await fx.ScanAsync(async r =>
        {
            round++;
            Expect(fx.InspectSessionKey("task-advisor", "sched-task-1") == turn1Session, "session key drifted on turn 2");
            var workspace = Path.Combine(Path.GetDirectoryName(r)!, "workspace");
            var eventId = fx.EventId("task-advisor", "sched-task-1");
            var resultJson = JsonHelp.ParseObject(File.ReadAllText(Path.Combine(workspace, $"bots/task-advisor/events/{eventId}/result-1.json")));
            Expect(resultJson["body"]?.GetValue<string>() == "マイルストーン: 3/5",
                "round 2 did not receive fetch result");
            await fx.CommitOperationsAsync(r, "進捗案内",
                new JsonArray(new JsonObject { ["capability_id"] = "native-reply", ["arguments"] = new JsonObject { ["body"] = "マイルストーンが残り2件です。" } }));
            return new AgentRun(0, "", "", false);
        });
        Expect(scan2["processed"]!.GetValue<int>() == 1 && round == 2, "task scan2 failed");

        var resp2 = fx.ReadResponse(schedKey);
        Expect(resp2["state"]?.GetValue<string>() == "execute", "expected execute for native-reply");
        var opId2 = resp2["operation_id"]!.GetValue<string>();
        fx.WriteStarted(schedKey, resp2["started_file"]!.GetValue<string>(), opId2, "native-reply");
        fx.WriteResult(schedKey, resp2["result_file"]!.GetValue<string>(), new JsonObject
        {
            ["operation_id"] = opId2,
            ["status"] = "prepared"
        });

        var scan3 = await fx.ScanAsync(_ => throw new InvalidOperationException("model invoked on reply result"));
        Expect(scan3["processed"]!.GetValue<int>() == 1, "task scan3 failed");
        var resp3 = fx.ReadResponse(schedKey);
        Expect(resp3["state"]?.GetValue<string>() == "finished"
            && resp3["outcome"]?.GetValue<string>() == "notify"
            && resp3["last_operation_id"]?.GetValue<string>() == opId2
            && resp3["delivery_status"]?.GetValue<string>() == "prepared"
            && resp3["delivery_reference"] is null,
            "unexpected finished response: " + resp3.ToJsonString());

        var taskEvent = fx.EventId("task-advisor", "sched-task-1");
        foreach (var file in new[] { "input.txt", "decision-1.json", "result-1.json", "decision-2.json", "result-2.json" })
            Expect((await fx.ShowAsync($"bots/task-advisor/events/{taskEvent}/{file}")).Length > 0, "missing published " + file);

        // Terminal directory skipped in O(1).
        var scan4 = await fx.ScanAsync(_ => throw new InvalidOperationException("model invoked on skipped"));
        Expect(scan4["skipped"]!.GetValue<int>() == 1, "finished directory was not skipped");

        // Multi-operation batch queueing: 2 ops handed off sequentially with ZERO LLM call in between, then Turn 2 sees both results.
        var batchKey = fx.ReqKey("task-advisor", "batch-task-1");
        fx.WriteRequest("task-advisor", "routine", "batch-task-1", "2件連続取得テスト");
        await fx.ScanAsync(async r =>
        {
            await fx.CommitOperationsAsync(r, "2件取得", new JsonArray(
                new JsonObject { ["capability_id"] = "notion-fetch", ["arguments"] = new JsonObject { ["target"] = "対象1" } },
                new JsonObject { ["capability_id"] = "notion-fetch", ["arguments"] = new JsonObject { ["target"] = "対象2" } }
            ));
            return new AgentRun(0, "", "", false);
        });
        var bExec1 = fx.ReadResponse(batchKey);
        var bOp1 = bExec1["operation_id"]!.GetValue<string>();
        Expect(bExec1["operation"]?["arguments"]?["target"]?.ToString() == "対象1", "expected op 1 target");
        fx.WriteStarted(batchKey, bExec1["started_file"]!.GetValue<string>(), bOp1, "notion-fetch");
        fx.WriteResult(batchKey, bExec1["result_file"]!.GetValue<string>(), new JsonObject { ["operation_id"] = bOp1, ["status"] = "succeeded", ["body"] = "res-1" });

        // Handoff to op 2 must invoke zero LLM calls and zero Git publish.
        await fx.ScanAsync(_ => throw new InvalidOperationException("model invoked between queued operations"));
        var bExec2 = fx.ReadResponse(batchKey);
        var bOp2 = bExec2["operation_id"]!.GetValue<string>();
        Expect(bOp2 != bOp1 && bExec2["operation"]?["arguments"]?["target"]?.ToString() == "対象2", "expected op 2 target");
        fx.WriteStarted(batchKey, bExec2["started_file"]!.GetValue<string>(), bOp2, "notion-fetch");
        fx.WriteResult(batchKey, bExec2["result_file"]!.GetValue<string>(), new JsonObject { ["operation_id"] = bOp2, ["status"] = "succeeded", ["body"] = "res-2" });

        await fx.ScanAsync(async r =>
        {
            var workspace = Path.Combine(Path.GetDirectoryName(r)!, "workspace");
            var evDir = Path.Combine(workspace, $"bots/task-advisor/events/{fx.EventId("task-advisor", "batch-task-1")}");
            Expect(File.ReadAllText(Path.Combine(evDir, "result-1.json")).Contains("res-1")
                && File.ReadAllText(Path.Combine(evDir, "result-2.json")).Contains("res-2"),
                "Turn 2 workspace missing batch results");
            await fx.CommitCompleteAsync(r, "quiet", "バッチ完了");
            return new AgentRun(0, "", "", false);
        });
        Expect(fx.ReadResponse(batchKey)["state"]?.ToString() == "finished", "batch event did not finish");

        // Chat correction edits workspace file directly, then independent scheduled sees it and finishes quiet.
        var chatKey = fx.ReqKey("task-advisor", "chat-corr-1");
        fx.WriteRequest("task-advisor", "chat", "chat-corr-1", "マイルストーンは5件完了しました");
        await fx.ScanAsync(async r =>
        {
            var workspace = Path.Combine(Path.GetDirectoryName(r)!, "workspace");
            var progressPath = Path.Combine(workspace, "bots/task-advisor/external-memory/progress.md");
            var updated = File.ReadAllText(progressPath).Replace("マイルストーン: 3/5", "マイルストーン: 5/5", StringComparison.Ordinal);
            File.WriteAllText(progressPath, updated, Utf8NoBom);
            await fx.CommitCompleteAsync(r, "updated", "本人訂正");
            return new AgentRun(0, "", "", false);
        });
        var chatResp = fx.ReadResponse(chatKey);
        Expect(chatResp["state"]?.GetValue<string>() == "finished" && chatResp["outcome"]?.GetValue<string>() == "updated", "chat update did not finish");
        Expect((await fx.ShowAsync("bots/task-advisor/external-memory/progress.md")).Contains("マイルストーン: 5/5"), "memory update not published");

        var sched2Key = fx.ReqKey("task-advisor", "sched-task-2");
        fx.WriteRequest("task-advisor", "routine", "sched-task-2", "次回のプロジェクトA定期判断");
        await fx.ScanAsync(async r =>
        {
            var workspace = Path.Combine(Path.GetDirectoryName(r)!, "workspace");
            Expect(File.ReadAllText(Path.Combine(workspace, "bots/task-advisor/external-memory/progress.md")).Contains("マイルストーン: 5/5"),
                "subsequent scheduled run did not read updated memory");
            await fx.CommitCompleteAsync(r, "quiet", "目標到達");
            return new AgentRun(0, "", "", false);
        });
        var sched2Resp = fx.ReadResponse(sched2Key);
        Expect(sched2Resp["state"]?.GetValue<string>() == "finished"
            && sched2Resp["outcome"]?.GetValue<string>() == "quiet"
            && sched2Resp["delivery_status"] is null, "sched-task-2 did not finish quiet");
    }

    private static async Task TestDigestScheduledChatAndDeliveryAsync()
    {
        await using var fx = await TestFixture.CreateAsync("digest");
        var qKey = fx.ReqKey("digest-advisor", "digest-sched-quiet");
        fx.WriteRequest("digest-advisor", "routine", "digest-sched-quiet", "朝のダイジェスト定期");
        await fx.ScanAsync(async r =>
        {
            await fx.CommitCompleteAsync(r, "quiet", "候補なし");
            return new AgentRun(0, "", "", false);
        });
        Expect(fx.ReadResponse(qKey)["outcome"]?.GetValue<string>() == "quiet", "digest quiet failed");

        // Day 1 prepared notification does not block Day 2 independent recommendation.
        var day1Key = fx.ReqKey("digest-advisor", "digest-day-1");
        fx.WriteRequest("digest-advisor", "routine", "digest-day-1", "1日目のダイジェスト定期");
        await fx.ScanAsync(r => fx.CommitOperationsAsync(r, "新着記事",
            new JsonArray(new JsonObject { ["capability_id"] = "native-reply", ["arguments"] = new JsonObject { ["body"] = "N20261204-01 https://example.org/day1" } })));
        var day1Op = fx.ReadResponse(day1Key)["operation_id"]!.GetValue<string>();
        fx.WriteStarted(day1Key, $"started-{day1Op}.json", day1Op, "native-reply");
        fx.WriteResult(day1Key, $"result-{day1Op}.json", new JsonObject { ["operation_id"] = day1Op, ["status"] = "prepared" });
        await fx.ScanAsync(_ => throw new InvalidOperationException("model invoked on day1 result"));
        var day1Fin = fx.ReadResponse(day1Key);
        Expect(day1Fin["state"]?.GetValue<string>() == "finished" && day1Fin["delivery_status"]?.GetValue<string>() == "prepared", "day1 prepared mismatch");

        var day2Key = fx.ReqKey("digest-advisor", "digest-day-2");
        fx.WriteRequest("digest-advisor", "routine", "digest-day-2", "2日目のダイジェスト定期");
        await fx.ScanAsync(r => fx.CommitOperationsAsync(r, "翌日記事",
            new JsonArray(new JsonObject { ["capability_id"] = "native-reply", ["arguments"] = new JsonObject { ["body"] = "N20261205-01 https://example.org/day2" } })));
        Expect(fx.ReadResponse(day2Key)["state"]?.GetValue<string>() == "execute", "day1 prepared blocked day2");
        var day2Op = fx.ReadResponse(day2Key)["operation_id"]!.GetValue<string>();
        fx.WriteStarted(day2Key, $"started-{day2Op}.json", day2Op, "native-reply");
        fx.WriteResult(day2Key, $"result-{day2Op}.json", new JsonObject { ["operation_id"] = day2Op, ["status"] = "prepared" });
        await fx.ScanAsync(_ => throw new InvalidOperationException("model invoked on day2 result"));

        // Chat with reply_to confirms Day 1 prepared reply + runs notion-append + native-reply with delivery_reference.
        var chatKey = fx.ReqKey("digest-advisor", "digest-chat-1");
        const string quote = "day1の記事は興味あり。保存して";
        fx.WriteRequest("digest-advisor", "chat", "digest-chat-1", quote, replyTo: day1Op);
        await fx.ScanAsync(async r =>
        {
            var body = "N20261204-01 https://example.org/day1";
            var confirmation = new JsonObject
            {
                ["operation_id"] = day1Op,
                ["body_sha256"] = Hashing.Sha256(body),
                ["source_quote"] = quote
            };
            await fx.CommitOperationsAsync(r, "明示的な興味ありのため保存",
                new JsonArray(new JsonObject { ["capability_id"] = "notion-append", ["arguments"] = new JsonObject { ["body"] = "https://example.org/day1" } }),
                confirmation);
            return new AgentRun(0, "", "", false);
        });
        var saveResp = fx.ReadResponse(chatKey);
        Expect(saveResp["state"]?.GetValue<string>() == "execute" && saveResp["operation"]?["capability_id"]?.GetValue<string>() == "notion-append", "notion-append not handed off");
        var saveOp = saveResp["operation_id"]!.GetValue<string>();
        fx.WriteStarted(chatKey, $"started-{saveOp}.json", saveOp, "notion-append");
        fx.WriteResult(chatKey, saveResp["result_file"]!.GetValue<string>(), new JsonObject { ["operation_id"] = saveOp, ["status"] = "succeeded", ["body"] = "saved" });
        await fx.ScanAsync(r => fx.CommitOperationsAsync(r, "保存報告",
            new JsonArray(new JsonObject { ["capability_id"] = "native-reply", ["arguments"] = new JsonObject { ["body"] = "ブックマークに保存しました。" } })));
        var repResp = fx.ReadResponse(chatKey);
        var repOp = repResp["operation_id"]!.GetValue<string>();
        fx.WriteStarted(chatKey, $"started-{repOp}.json", repOp, "native-reply");
        fx.WriteResult(chatKey, repResp["result_file"]!.GetValue<string>(), new JsonObject
        {
            ["operation_id"] = repOp,
            ["status"] = "succeeded",
            ["delivery_reference"] = "dot-msg-99"
        });
        await fx.ScanAsync(_ => throw new InvalidOperationException("model invoked on chat reply result"));
        var chatFin = fx.ReadResponse(chatKey);
        Expect(chatFin["state"]?.GetValue<string>() == "finished"
            && chatFin["delivery_status"]?.GetValue<string>() == "confirmed"
            && chatFin["delivery_reference"]?.GetValue<string>() == "dot-msg-99",
            "confirmed delivery fields missing: " + chatFin.ToJsonString());
        var history = await fx.ShowAsync("bots/digest-advisor/history.md");
        Expect(history.Contains("## 受領確認") && history.Contains(day1Op) && history.Contains("delivery_reference: dot-msg-99"),
            "digest history missing ack or delivery confirmation");
    }

    private static async Task TestBotCapAndErrorIsolationAsync()
    {
        await using var fx = await TestFixture.CreateAsync("cap");

        // --bots rejects bot with allow_dot_exchange=false at startup.
        var badFlags = new Dictionary<string, string>(fx.Flags) { ["bots"] = "x-post-watcher" };
        var usageErr = await ThrowsAsync(() => RunAsync(badFlags));
        Expect(usageErr.Code == "usage", "x-post-watcher was accepted in --bots");

        // Disallowed bot request + malformed request + valid sibling in one scan.
        var xKey = fx.ReqKey("x-post-watcher", "x-1");
        fx.WriteRequest("x-post-watcher", "routine", "x-1", "X投稿");
        var badKey = "malformed-dir";
        var badDir = Directory.CreateDirectory(Path.Combine(fx.ExchangeDir, badKey)).FullName;
        File.WriteAllText(Path.Combine(badDir, "request.json"), "{not-json", Utf8NoBom);
        var validKey = fx.ReqKey("task-advisor", "valid-1");
        fx.WriteRequest("task-advisor", "routine", "valid-1", "正常依頼");

        var scan = await fx.ScanAsync(r => fx.CommitCompleteAsync(r, "quiet", "静観"));
        Expect(scan["errors"]!.GetValue<int>() == 2 && scan["processed"]!.GetValue<int>() == 1, "error isolation failed: " + scan.ToJsonString());
        Expect(fx.ReadResponse(xKey)["error_code"]?.GetValue<string>() == "bot_not_allowed", "expected bot_not_allowed");
        Expect(fx.ReadResponse(badKey)["error_code"]?.GetValue<string>() == "invalid_request", "expected invalid_request");
        Expect(fx.ReadResponse(validKey)["state"]?.GetValue<string>() == "finished", "valid sibling did not finish");

        // Unregistered/retired capability request from digest-advisor throws capability inside turn and fails cleanly if uncommitted.
        var retiredKey = fx.ReqKey("digest-advisor", "digest-retired-fetch");
        fx.WriteRequest("digest-advisor", "routine", "digest-retired-fetch", "旧取得能力廃止確認");
        var retiredScan = await fx.ScanAsync(r => fx.CommitOperationsAsync(r, "旧操作",
            new JsonArray(new JsonObject { ["capability_id"] = "news-fetch", ["arguments"] = new JsonObject() })));
        Expect(retiredScan["errors"]!.GetValue<int>() == 1, "retired capability did not record error");
        var retiredResp = fx.ReadResponse(retiredKey);
        Expect(retiredResp["state"]?.GetValue<string>() == "error" && retiredResp["error_code"]?.GetValue<string>() == "capability",
            "expected capability error for unregistered capability: " + retiredResp.ToJsonString());

        // Event conflict check when same event submitted with different text.
        var dupDir = Directory.CreateDirectory(Path.Combine(fx.ExchangeDir, "conflict-dir")).FullName;
        File.WriteAllText(Path.Combine(dupDir, "request.json"), new JsonObject
        {
            ["bot"] = "task-advisor",
            ["trigger"] = "routine",
            ["event"] = "valid-1",
            ["text"] = "別本文"
        }.ToJsonString(), Utf8NoBom);
        await fx.ScanAsync(_ => throw new InvalidOperationException("model called on conflict"));
        Expect(fx.ReadResponse("conflict-dir")["error_code"]?.GetValue<string>() == "event_conflict", "expected event_conflict");
    }

    private static async Task TestRecoveryAndInFlightPreservationAsync()
    {
        await using var fx = await TestFixture.CreateAsync("recovery");

        // 1. preparing recovery on same event and turn == 1 automatically without deleting response.json.
        var prepKey = fx.ReqKey("task-advisor", "prep-1");
        fx.WriteRequest("task-advisor", "routine", "prep-1", "準備中断テスト");
        var movedRemote = fx.Remote + ".offline";
        Directory.Move(fx.Remote, movedRemote);
        var prepScan = await fx.ScanAsync(_ => throw new InvalidOperationException("model called while remote offline"));
        Expect(prepScan["errors"]!.GetValue<int>() == 1, "expected error during offline SnapshotAsync");
        var prepErr = fx.ReadResponse(prepKey);
        Expect(prepErr["state"]?.GetValue<string>() == "error"
            && prepErr["outreach_phase"]?.GetValue<string>() == "preparing"
            && prepErr["retryable"]?.GetValue<bool>() == true,
            "expected retryable preparing error recorded: " + prepErr.ToJsonString());
        Directory.Move(movedRemote, fx.Remote);
        var prepRecover = await fx.ScanAsync(r => fx.CommitCompleteAsync(r, "quiet", "回復成功"));
        Expect(prepRecover["processed"]!.GetValue<int>() == 1, "preparing automatic recovery did not run");
        var prepDone = fx.ReadResponse(prepKey);
        Expect(prepDone["state"]?.GetValue<string>() == "finished" && prepDone["step"]!.GetValue<int>() == 1,
            "preparing recovery incremented step or did not finish");

        // 2. Host crash in waiting before execute written (no started_file) -> materializes execute; duplicate dir -> handoff_already_issued.
        var crashEvent = "crash-wait-1";
        var crashInput = Path.Combine(fx.Root, "crash-input.txt");
        File.WriteAllText(crashInput, "待ち中クラッシュ", Utf8NoBom);
        await Outreach.RunAsync("start", new Dictionary<string, string>
        {
            ["catalog"] = fx.CatalogPath,
            ["data-root"] = fx.DataRoot,
            ["remote"] = fx.Remote,
            ["bot"] = "task-advisor",
            ["event"] = crashEvent,
            ["backend"] = "openclaw",
            ["trigger"] = "routine",
            ["text-file"] = crashInput
        }, r => fx.CommitOperationsAsync(r, "取得",
            new JsonArray(new JsonObject { ["capability_id"] = "notion-fetch", ["arguments"] = new JsonObject { ["target"] = "プロジェクトA" } })));

        var ownerKey = fx.ReqKey("task-advisor", crashEvent);
        fx.WriteRequest("task-advisor", "routine", crashEvent, "待ち中クラッシュ");
        WriteProcessing(Path.Combine(fx.ExchangeDir, ownerKey, "response.json"), fx.EventId("task-advisor", crashEvent), "start", 1, null);

        var dupWaitKey = "dup-wait-dir";
        fx.WriteRequestTo(dupWaitKey, "task-advisor", "routine", crashEvent, "待ち中クラッシュ");

        await fx.ScanAsync(_ => throw new InvalidOperationException("model called during waiting recovery"));
        var ownerResp = fx.ReadResponse(ownerKey);
        Expect(ownerResp["state"]?.GetValue<string>() == "execute" && ownerResp["operation"]?["capability_id"]?.GetValue<string>() == "notion-fetch",
            "crash recovery did not materialize execute: " + ownerResp.ToJsonString());
        Expect(fx.ReadResponse(dupWaitKey)["error_code"]?.GetValue<string>() == "handoff_already_issued",
            "duplicate dir did not get handoff_already_issued");

        // 3. Host crash when started_file already exists -> recovers as state="waiting", then accepts real result.
        var opCrash = ownerResp["operation_id"]!.GetValue<string>();
        fx.WriteStarted(ownerKey, ownerResp["started_file"]!.GetValue<string>(), opCrash, "notion-fetch");
        WriteProcessing(Path.Combine(fx.ExchangeDir, ownerKey, "response.json"), fx.EventId("task-advisor", crashEvent), "recover", 1, opCrash);
        var waitRecovery = await fx.ScanAsync(_ => throw new InvalidOperationException("model called during started waiting recovery"));
        Expect(waitRecovery["waiting"]!.GetValue<int>() == 1, "started_file recovery should yield waiting");
        var waitResp = fx.ReadResponse(ownerKey);
        Expect(waitResp["state"]?.GetValue<string>() == "waiting"
            && waitResp["operation"] is null
            && waitResp["operation_id"]?.GetValue<string>() == opCrash,
            "expected state=waiting with null operation: " + waitResp.ToJsonString());

        fx.WriteResult(ownerKey, $"result-{opCrash}.json", new JsonObject { ["operation_id"] = opCrash, ["status"] = "succeeded", ["body"] = "real-notion-data" });
        await fx.ScanAsync(r => fx.CommitCompleteAsync(r, "quiet", "実結果で確認完了"));
        var recoveredFinal = fx.ReadResponse(ownerKey);
        Expect(recoveredFinal["state"]?.GetValue<string>() == "finished" && recoveredFinal["outcome"]?.GetValue<string>() == "quiet",
            "in-flight real result was not accepted after waiting recovery");

        // Owner-written status="unknown" publishes unknown cleanly.
        var unkKey = fx.ReqKey("task-advisor", "unk-op-1");
        fx.WriteRequest("task-advisor", "routine", "unk-op-1", "不明テスト");
        await fx.ScanAsync(r => fx.CommitOperationsAsync(r, "質問",
            new JsonArray(new JsonObject { ["capability_id"] = "notion-question", ["arguments"] = new JsonObject { ["target"] = "課題欄", ["question"] = "完了しましたか" } })));
        var unkOp = fx.ReadResponse(unkKey)["operation_id"]!.GetValue<string>();
        fx.WriteStarted(unkKey, $"started-{unkOp}.json", unkOp, "notion-question");
        fx.WriteResult(unkKey, $"result-{unkOp}.json", new JsonObject { ["operation_id"] = unkOp, ["status"] = "unknown", ["body"] = "timed out" });
        await fx.ScanAsync(r => fx.CommitCompleteAsync(r, "uncertain", "質問結果不明"));
        Expect(fx.ReadResponse(unkKey)["outcome"]?.GetValue<string>() == "uncertain", "unknown result did not finish uncertain");

        // 4. publishing fail-once automatic recovery (without deleting response.json) vs semantic premise_changed stop.
        fx.InstallFailOnceHook();
        var pubReplyKey = fx.ReqKey("digest-advisor", "pub-reply-1");
        fx.WriteRequest("digest-advisor", "routine", "pub-reply-1", "公開リトライテスト");
        await fx.ScanAsync(r => fx.CommitOperationsAsync(r, "テスト",
            new JsonArray(new JsonObject { ["capability_id"] = "native-reply", ["arguments"] = new JsonObject { ["body"] = "通知本文" } })));
        var pubReplyOp = fx.ReadResponse(pubReplyKey)["operation_id"]!.GetValue<string>();
        fx.WriteStarted(pubReplyKey, $"started-{pubReplyOp}.json", pubReplyOp, "native-reply");
        fx.WriteResult(pubReplyKey, $"result-{pubReplyOp}.json", new JsonObject { ["operation_id"] = pubReplyOp, ["status"] = "prepared" });
        File.WriteAllText(Path.Combine(fx.Remote, "fail-once"), "1", Utf8NoBom);
        await fx.ScanAsync(_ => Task.FromResult(new AgentRun(0, "", "", false)));
        var pubReplyErr = fx.ReadResponse(pubReplyKey);
        Expect(pubReplyErr["error_code"]?.GetValue<string>() == "publication_blocked"
            && pubReplyErr["retryable"]?.GetValue<bool>() == true,
            "expected retryable publication_blocked: " + pubReplyErr.ToJsonString());
        await fx.ScanAsync(_ => throw new InvalidOperationException("model called on reply publish recovery"));
        Expect(fx.ReadResponse(pubReplyKey)["state"]?.GetValue<string>() == "finished"
            && fx.ReadResponse(pubReplyKey)["delivery_status"]?.GetValue<string>() == "prepared", "reply publish recovery failed");

        var pubFetchKey = fx.ReqKey("task-advisor", "pub-fetch-1");
        fx.WriteRequest("task-advisor", "routine", "pub-fetch-1", "フェッチ公開リトライ");
        await fx.ScanAsync(r => fx.CommitOperationsAsync(r, "読取",
            new JsonArray(new JsonObject { ["capability_id"] = "notion-fetch", ["arguments"] = new JsonObject { ["target"] = "プロジェクトA" } })));
        var pubFetchOp = fx.ReadResponse(pubFetchKey)["operation_id"]!.GetValue<string>();
        fx.WriteStarted(pubFetchKey, $"started-{pubFetchOp}.json", pubFetchOp, "notion-fetch");
        fx.WriteResult(pubFetchKey, $"result-{pubFetchOp}.json", new JsonObject { ["operation_id"] = pubFetchOp, ["status"] = "succeeded", ["body"] = "ok" });
        File.WriteAllText(Path.Combine(fx.Remote, "fail-once"), "1", Utf8NoBom);
        await fx.ScanAsync(_ => Task.FromResult(new AgentRun(0, "", "", false)));
        var pubFetchErr = fx.ReadResponse(pubFetchKey);
        Expect(pubFetchErr["error_code"]?.GetValue<string>() == "publication_blocked"
            && pubFetchErr["retryable"]?.GetValue<bool>() == true,
            "expected retryable fetch publication_blocked: " + pubFetchErr.ToJsonString());
        await fx.ScanAsync(r => fx.CommitCompleteAsync(r, "quiet", "再判断完了"));
        Expect(fx.ReadResponse(pubFetchKey)["state"]?.GetValue<string>() == "finished", "fetch publish recovery did not enter round 2");

        // 4b. Semantic premise_changed stops immediately as non-retryable error and is skipped on subsequent scans.
        var semKey = fx.ReqKey("digest-advisor", "semantic-stop-1");
        fx.WriteRequest("digest-advisor", "routine", "semantic-stop-1", "意味的競合テスト");
        var semScan1 = await fx.ScanAsync(async r =>
        {
            await fx.PushFileAsync("bots/x-post-watcher/history.md", "先行変更 https://example.org/raced");
            return await fx.CommitOperationsAsync(r, "競合通知",
                new JsonArray(new JsonObject { ["capability_id"] = "native-reply", ["arguments"] = new JsonObject { ["body"] = "案内 https://example.org/raced" } }));
        });
        Expect(semScan1["errors"]!.GetValue<int>() == 1, "expected semantic error count 1");
        var semErr = fx.ReadResponse(semKey);
        Expect(semErr["state"]?.GetValue<string>() == "error"
            && semErr["error_code"]?.GetValue<string>() == "premise_changed"
            && semErr["retryable"]?.GetValue<bool>() == false,
            "semantic stop must not be retryable: " + semErr.ToJsonString());
        var semScan2 = await fx.ScanAsync(_ => throw new InvalidOperationException("model called on non-retryable semantic stop"));
        Expect(semScan2["processed"]!.GetValue<int>() == 0 && semScan2["errors"]!.GetValue<int>() == 0,
            "semantic stop was retried: " + semScan2.ToJsonString());

        // 4c. Watch mode (--fallback-seconds 0) retries transient publish failures via retry timer without extra file events,
        //     and stops self-waking as watch_retries_exhausted=true when retries are exhausted (still recoverable by once).
        var watchPubKey = fx.ReqKey("digest-advisor", "watch-pub-1");
        var watchPubReqDir = Directory.CreateDirectory(Path.Combine(fx.ExchangeDir, watchPubKey)).FullName;
        var watchFailKey = fx.ReqKey("task-advisor", "watch-fail-1");
        var watchFailReqDir = Directory.CreateDirectory(Path.Combine(fx.ExchangeDir, watchFailKey)).FullName;
        var watchPubFlags = new Dictionary<string, string>(fx.Flags) { ["mode"] = "watch", ["fallback-seconds"] = "0" };
        using var watchRetryCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var watchRetryTask = RunAsync(watchPubFlags, r =>
        {
            var evDir = Path.GetDirectoryName(Path.GetDirectoryName(r)!)!;
            var inputTxt = File.ReadAllText(Path.Combine(evDir, "input.txt"));
            if (inputTxt == "watch一時障害テスト")
                return fx.CommitOperationsAsync(r, "通知", new JsonArray(new JsonObject { ["capability_id"] = "native-reply", ["arguments"] = new JsonObject { ["body"] = "Watch再公開本文" } }));
            return fx.CommitCompleteAsync(r, "quiet", "Exhaustedテスト");
        }, watchRetryCts.Token, watchRetryDelaysMs: [50, 100]);

        await Task.Delay(150);
        fx.WriteRequest("digest-advisor", "routine", "watch-pub-1", "watch一時障害テスト");
        var watchPubExec = await WaitForResponseStateAsync(watchPubReqDir, "execute", TimeSpan.FromSeconds(5), watchRetryCts.Token);
        var watchPubOp = watchPubExec["operation_id"]!.GetValue<string>();
        fx.WriteStarted(watchPubKey, watchPubExec["started_file"]!.GetValue<string>(), watchPubOp, "native-reply");
        File.WriteAllText(Path.Combine(fx.Remote, "fail-once"), "1", Utf8NoBom);
        fx.WriteResult(watchPubKey, watchPubExec["result_file"]!.GetValue<string>(), new JsonObject { ["operation_id"] = watchPubOp, ["status"] = "prepared" });

        var watchPubFin = await WaitForResponseStateAsync(watchPubReqDir, "finished", TimeSpan.FromSeconds(5), watchRetryCts.Token);
        Expect(watchPubFin["delivery_status"]?.GetValue<string>() == "prepared",
            "watch transient publish recovery failed: " + watchPubFin.ToJsonString());

        Directory.Move(fx.Remote, movedRemote);
        fx.WriteRequest("task-advisor", "routine", "watch-fail-1", "watch上限到達テスト");
        var watchFailErr = await WaitForResponseStateAsync(watchFailReqDir, "error", TimeSpan.FromSeconds(5), watchRetryCts.Token);
        Expect(watchFailErr["retryable"]?.GetValue<bool>() == true
            && watchFailErr["watch_retries_exhausted"]?.GetValue<bool>() == true
            && watchFailErr["retry_count"]?.GetValue<int>() == 3,
            "expected exhausted transient error: " + watchFailErr.ToJsonString());

        await Task.Delay(150);
        watchRetryCts.Cancel();
        var watchRetrySummary = await watchRetryTask;
        Expect(watchRetrySummary["scans"]!.GetValue<int>() <= 12,
            "watch kept looping after exhausting transient retries: " + watchRetrySummary.ToJsonString());

        Directory.Move(movedRemote, fx.Remote);
        var onceAfterWatch = await fx.ScanAsync(r => fx.CommitCompleteAsync(r, "quiet", "once回収"));
        Expect(onceAfterWatch["processed"]!.GetValue<int>() == 1
            && fx.ReadResponse(watchFailKey)["state"]?.GetValue<string>() == "finished",
            "once scan did not recover watch-exhausted transient error");

        // 5. judging without turn_committed fails cleanly with interrupted_judgment (0 model launches).
        var judgEvent = "judg-interrupted";
        var judgInput = Path.Combine(fx.Root, "judg-input.txt");
        File.WriteAllText(judgInput, "中断テスト", Utf8NoBom);
        try
        {
            await Outreach.RunAsync("start", new Dictionary<string, string>
            {
                ["catalog"] = fx.CatalogPath,
                ["data-root"] = fx.DataRoot,
                ["remote"] = fx.Remote,
                ["bot"] = "task-advisor",
                ["event"] = judgEvent,
                ["backend"] = "openclaw",
                ["trigger"] = "routine",
                ["text-file"] = judgInput
            }, _ => throw new InvalidOperationException("simulated crash after judging save"));
        }
        catch (InvalidOperationException) { }
        var judgKey = fx.ReqKey("task-advisor", judgEvent);
        fx.WriteRequest("task-advisor", "routine", judgEvent, "中断テスト");
        await fx.ScanAsync(_ => throw new InvalidOperationException("model launched during interrupted judging"));
        var judgResp = fx.ReadResponse(judgKey);
        Expect(judgResp["state"]?.GetValue<string>() == "error" && judgResp["error_code"]?.GetValue<string>() == "interrupted_judgment",
            "expected interrupted_judgment error: " + judgResp.ToJsonString());

        // 6. Result submitted without started marker is rejected with missing_started_marker.
        var noStartKey = fx.ReqKey("task-advisor", "no-start-1");
        fx.WriteRequest("task-advisor", "routine", "no-start-1", "開始印欠落テスト");
        await fx.ScanAsync(r => fx.CommitOperationsAsync(r, "読取",
            new JsonArray(new JsonObject { ["capability_id"] = "notion-fetch", ["arguments"] = new JsonObject { ["target"] = "プロジェクトA" } })));
        var noStartOp = fx.ReadResponse(noStartKey)["operation_id"]!.GetValue<string>();
        fx.WriteResult(noStartKey, $"result-{noStartOp}.json", new JsonObject { ["operation_id"] = noStartOp, ["status"] = "succeeded", ["body"] = "bypass" });
        await fx.ScanAsync(_ => throw new InvalidOperationException("model called on missing_started_marker"));
        Expect(fx.ReadResponse(noStartKey)["error_code"]?.GetValue<string>() == "missing_started_marker",
            "result without started marker was accepted");

        // 7. Watch mode wakes up purely via FileSystemWatcher (--fallback-seconds 0) without polling.
        var badFallback = new Dictionary<string, string>(fx.Flags) { ["mode"] = "watch", ["fallback-seconds"] = "-1" };
        Expect((await ThrowsAsync(() => RunAsync(badFallback))).Code == "usage", "negative --fallback-seconds accepted");

        var fswKey = fx.ReqKey("task-advisor", "fsw-event-1");
        var fswReqDir = Directory.CreateDirectory(Path.Combine(fx.ExchangeDir, fswKey)).FullName;
        var watchFlags = new Dictionary<string, string>(fx.Flags) { ["mode"] = "watch", ["fallback-seconds"] = "0" };
        using var watchCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var watchTask = RunAsync(watchFlags, r =>
        {
            var roundDir = Path.GetFileName(r);
            return roundDir == "round-1"
                ? fx.CommitOperationsAsync(r, "FSW読取",
                    new JsonArray(new JsonObject { ["capability_id"] = "notion-fetch", ["arguments"] = new JsonObject { ["target"] = "プロジェクトA" } }))
                : fx.CommitCompleteAsync(r, "quiet", "FSW完了");
        }, watchCts.Token);

        await Task.Delay(150);
        fx.WriteRequest("task-advisor", "routine", "fsw-event-1", "イベント駆動監視テスト");
        var fswExec = await WaitForResponseStateAsync(fswReqDir, "execute", TimeSpan.FromSeconds(5), watchCts.Token);
        var fswOpId = fswExec["operation_id"]!.GetValue<string>();
        fx.WriteStarted(fswKey, fswExec["started_file"]!.GetValue<string>(), fswOpId, "notion-fetch");
        fx.WriteResult(fswKey, fswExec["result_file"]!.GetValue<string>(), new JsonObject
        {
            ["operation_id"] = fswOpId,
            ["status"] = "succeeded",
            ["body"] = "fsw-ok"
        });
        var fswDone = await WaitForResponseStateAsync(fswReqDir, "finished", TimeSpan.FromSeconds(5), watchCts.Token);
        Expect(fswDone["outcome"]?.GetValue<string>() == "quiet", "expected quiet after FSW result");

        watchCts.Cancel();
        var watchSummary = await watchTask;
        var scans = watchSummary["scans"]!.GetValue<int>();
        Expect(watchSummary["status"]?.GetValue<string>() == "ok"
            && watchSummary["mode"]?.GetValue<string>() == "watch"
            && watchSummary["processed"]!.GetValue<int>() == 2
            && scans >= 3 && scans <= 10
            && watchSummary["skipped"]!.GetValue<int>() >= 1,
            "unexpected FileSystemWatcher summary: " + watchSummary.ToJsonString());

        // 8. Concurrent host lock returns busy.
        using (new ExclusiveLock(Path.Combine(fx.DataRoot, "locks", "dot-exchange-host.lock")))
        {
            var busy = await RunAsync(fx.Flags);
            Expect(busy["status"]?.GetValue<string>() == "busy", "expected busy when lock held");
        }
    }

    private static async Task<JsonObject> WaitForResponseStateAsync(
        string reqDir,
        string targetState,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var respPath = Path.Combine(reqDir, "response.json");
        using var signal = new SemaphoreSlim(0, 1);
        using var watcher = new FileSystemWatcher(reqDir, "response.json")
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime
        };
        void OnEvent(object _, FileSystemEventArgs __)
        {
            try { signal.Release(); }
            catch (SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
        }
        watcher.Created += OnEvent;
        watcher.Changed += OnEvent;
        watcher.Renamed += (_, __) => OnEvent(watcher, new FileSystemEventArgs(WatcherChangeTypes.Renamed, reqDir, "response.json"));
        watcher.EnableRaisingEvents = true;

        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            if (File.Exists(respPath))
            {
                try
                {
                    var parsed = JsonHelp.ParseObject(File.ReadAllText(respPath));
                    if (parsed["state"]?.GetValue<string>() == targetState) return parsed;
                }
                catch (IOException) { }
                catch (System.Text.Json.JsonException) { }
            }
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException($"Timed out waiting for response.json state={targetState} in {reqDir}");
            await signal.WaitAsync(remaining, cancellationToken);
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("DotExchange self-test failed: " + message);
    }

    private static async Task<RuntimeFailure> ThrowsAsync(Func<Task> action)
    {
        try { await action(); }
        catch (RuntimeFailure ex) { return ex; }
        throw new InvalidOperationException("Expected RuntimeFailure.");
    }

    private sealed class TestFixture : IAsyncDisposable
    {
        public string Root { get; }
        public string Remote { get; }
        public string DataRoot { get; }
        public string ExchangeDir { get; }
        public string CatalogPath { get; }
        public Dictionary<string, string> Flags { get; }

        private TestFixture(string root, string remote, string dataRoot, string catalogPath)
        {
            Root = root;
            Remote = remote;
            DataRoot = dataRoot;
            ExchangeDir = Path.Combine(dataRoot, "dot-exchange");
            CatalogPath = catalogPath;
            Flags = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["catalog"] = catalogPath,
                ["data-root"] = dataRoot,
                ["remote"] = remote,
                ["branch"] = "main",
                ["mode"] = "once"
            };
        }

        public static async Task<TestFixture> CreateAsync(string name)
        {
            Console.Error.WriteLine("dot-exchange self-test " + name);
            var root = Path.Combine(Path.GetTempPath(), "dot-exchange-" + name + "-" + Guid.NewGuid().ToString("N")[..8]);
            var remote = Path.Combine(root, "remote.git");
            var seed = Path.Combine(root, "seed");
            var data = Path.Combine(root, "data");
            var catalogPath = Path.Combine(root, "catalog.json");
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(catalogPath, SampleCatalogJson(), Utf8NoBom);
            await GitProcess.RequiredAsync(root, "init", "--bare", "-b", "main", remote);
            Directory.CreateDirectory(seed);
            await GitProcess.RequiredAsync(seed, "init", "-b", "main");
            await File.WriteAllTextAsync(Path.Combine(seed, ".gitattributes"), "* -text\n", Utf8NoBom);
            await WriteSeedAsync(seed, "bots/task-advisor/role.md", "# task role\n");
            await WriteSeedAsync(seed, "bots/task-advisor/external-memory/progress.md", "# task memory\nマイルストーン: 3/5\n");
            await WriteSeedAsync(seed, "bots/digest-advisor/role.md", "# digest role\n");
            await WriteSeedAsync(seed, "bots/digest-advisor/state.md", "# digest state\n");
            await WriteSeedAsync(seed, "bots/digest-advisor/history.md", "# digest history\n");
            await WriteSeedAsync(seed, "bots/x-post-watcher/role.md", "# x role\n");
            await WriteSeedAsync(seed, "bots/x-post-watcher/state.md", "# x state\n");
            await WriteSeedAsync(seed, "bots/x-post-watcher/history.md", "# x history\n");
            await WriteSeedAsync(seed, "shared/profile.md", "# profile\n関心: AI\n");
            await GitProcess.RequiredAsync(seed, "add", "-A");
            await GitProcess.RequiredAsync(seed, "commit", "-m", "seed");
            await GitProcess.RequiredAsync(seed, "remote", "add", "origin", remote);
            await GitProcess.RequiredAsync(seed, "push", "-u", "origin", "main");
            return new TestFixture(root, remote, data, catalogPath);
        }

        private static string SampleCatalogJson() => """
            {
              "resources": [
                {
                  "resource_id": "task-progress",
                  "path": "bots/task-advisor/external-memory/progress.md",
                  "writers": ["task-advisor"]
                },
                {
                  "resource_id": "shared-profile",
                  "path": "shared/profile.md",
                  "writers": ["digest-advisor", "x-post-watcher"],
                  "merge_chat_updates": true
                },
                {
                  "resource_id": "digest-state",
                  "path": "bots/digest-advisor/state.md",
                  "writers": ["digest-advisor"]
                },
                {
                  "resource_id": "watcher-state",
                  "path": "bots/x-post-watcher/state.md",
                  "writers": ["x-post-watcher"]
                }
              ],
              "bots": [
                {
                  "bot_id": "task-advisor",
                  "outreach": false,
                  "allow_dot_exchange": true,
                  "resources": ["task-progress"],
                  "capabilities": ["notion-question", "notion-fetch", "native-reply"]
                },
                {
                  "bot_id": "profile-advisor",
                  "outreach": false,
                  "allow_dot_exchange": true,
                  "agent_profile": {
                    "primary": { "provider": "codex", "model": "codex-test", "reasoning_effort": "high" },
                    "secondary": { "provider": "github-copilot", "model": "copilot-test", "reasoning_effort": "medium" }
                  },
                  "resources": ["task-progress"],
                  "capabilities": ["notion-fetch"]
                },
                {
                  "bot_id": "digest-advisor",
                  "outreach": true,
                  "allow_dot_exchange": true,
                  "resources": ["shared-profile", "digest-state"],
                  "capabilities": ["notion-append", "native-reply"],
                  "peer_bots": ["x-post-watcher"]
                },
                {
                  "bot_id": "x-post-watcher",
                  "outreach": true,
                  "allow_dot_exchange": false,
                  "resources": ["shared-profile", "watcher-state"],
                  "capabilities": ["x-fetch", "native-reply"],
                  "peer_bots": ["digest-advisor"]
                }
              ]
            }
            """;

        public string ReqKey(string bot, string eventKey) => Hashing.Sha256(bot + "|" + eventKey);

        public string EventId(string bot, string eventKey) => Outreach.ComputeEventId(Remote, "main", bot, eventKey);

        public Task<JsonObject> ScanAsync(Func<string, Task<AgentRun>> launch) => RunAsync(Flags, launch);

        public string? InspectSessionKey(string bot, string eventKey) =>
            Outreach.InspectEvent(DataRoot, Remote, "main", bot, eventKey).GatewaySessionKey;

        private static (string EventDir, string EventId, string TurnToken) ReadTurnContext(string round)
        {
            var agentRoot = Path.GetDirectoryName(round)!;
            var eventDir = Path.GetDirectoryName(agentRoot)!;
            var state = JsonHelp.ParseObject(File.ReadAllText(Path.Combine(eventDir, "state.json")));
            return (eventDir, Path.GetFileName(eventDir), JsonHelp.RequiredString(state, "turn_token"));
        }

        public async Task<AgentRun> CommitCompleteAsync(string round, string outcome, string reason, JsonObject? confirmation = null)
        {
            var (eventDir, eventId, token) = ReadTurnContext(round);
            var flags = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["catalog"] = CatalogPath,
                ["data-root"] = DataRoot,
                ["event-id"] = eventId,
                ["turn-token"] = token,
                ["outcome"] = outcome,
                ["reason"] = reason
            };
            if (confirmation is not null)
            {
                var confPath = Path.Combine(eventDir, "scratch", "conf.json");
                Directory.CreateDirectory(Path.GetDirectoryName(confPath)!);
                File.WriteAllText(confPath, confirmation.ToJsonString(), Utf8NoBom);
                flags["confirmation-file"] = confPath;
            }
            await Outreach.CompleteAsync(flags);
            return new AgentRun(0, "", "", false);
        }

        public async Task<AgentRun> CommitOperationsAsync(string round, string reason, JsonArray operations, JsonObject? confirmation = null)
        {
            var (eventDir, eventId, token) = ReadTurnContext(round);
            var scratch = Path.Combine(eventDir, "scratch");
            Directory.CreateDirectory(scratch);
            var opsPath = Path.Combine(scratch, "ops.json");
            File.WriteAllText(opsPath, operations.ToJsonString(), Utf8NoBom);
            var flags = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["catalog"] = CatalogPath,
                ["data-root"] = DataRoot,
                ["event-id"] = eventId,
                ["turn-token"] = token,
                ["reason"] = reason,
                ["operations-file"] = opsPath
            };
            if (confirmation is not null)
            {
                var confPath = Path.Combine(scratch, "conf.json");
                File.WriteAllText(confPath, confirmation.ToJsonString(), Utf8NoBom);
                flags["confirmation-file"] = confPath;
            }
            await Outreach.RequestOperationsAsync(flags);
            return new AgentRun(0, "", "", false);
        }

        public void WriteRequest(string bot, string trigger, string eventKey, string text, string? replyTo = null, string? receivedAtUtc = null) =>
            WriteRequestTo(ReqKey(bot, eventKey), bot, trigger, eventKey, text, replyTo, receivedAtUtc);

        public void WriteRequestTo(string dirName, string bot, string trigger, string eventKey, string text, string? replyTo = null, string? receivedAtUtc = null)
        {
            var req = new JsonObject
            {
                ["bot"] = bot,
                ["trigger"] = trigger,
                ["event"] = eventKey,
                ["text"] = text
            };
            if (replyTo is not null) req["reply_to"] = replyTo;
            req["received_at_utc"] = receivedAtUtc ?? DateTimeOffset.UtcNow.ToString("O");
            WriteTextAtomic(Path.Combine(ExchangeDir, dirName, "request.json"), req.ToJsonString());
        }

        public void WriteStarted(string dirName, string startedFile, string opId, string capability)
        {
            var path = Path.Combine(ExchangeDir, dirName, startedFile);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var json = new JsonObject
            {
                ["operation_id"] = opId,
                ["capability_id"] = capability,
                ["started_at_utc"] = DateTimeOffset.UtcNow.ToString("O")
            }.ToJsonString();
            var bytes = Utf8NoBom.GetBytes(json);
            stream.Write(bytes, 0, bytes.Length);
        }

        public void WriteResult(string dirName, string resultFile, JsonObject receipt) =>
            WriteTextAtomic(Path.Combine(ExchangeDir, dirName, resultFile), receipt.ToJsonString());

        public JsonObject ReadResponse(string dirName) =>
            JsonHelp.ParseObject(File.ReadAllText(Path.Combine(ExchangeDir, dirName, "response.json")));

        public async Task<string> ShowAsync(string relative) =>
            await GitProcess.RequiredAsync(Remote, "show", "main:" + relative);

        public async Task<string> PushFileAsync(string relative, string content)
        {
            var side = Path.Combine(Root, "side-" + Guid.NewGuid().ToString("N")[..8]);
            await GitProcess.RequiredAsync(Root, "clone", Remote, side);
            await GitProcess.RequiredAsync(side, "config", "user.name", "peer");
            await GitProcess.RequiredAsync(side, "config", "user.email", "peer@example.invalid");
            var path = Path.Combine(side, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content.Replace("\r\n", "\n", StringComparison.Ordinal), Utf8NoBom);
            await GitProcess.RequiredAsync(side, "add", "--", relative);
            await GitProcess.RequiredAsync(side, "commit", "-m", "side " + relative);
            await GitProcess.RequiredAsync(side, "push", "origin", "HEAD:refs/heads/main");
            return await GitProcess.RequiredAsync(side, "rev-parse", "HEAD");
        }

        public void InstallFailOnceHook()
        {
            var path = Path.Combine(Remote, "hooks", "pre-receive");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            const string script = "#!/bin/sh\nif [ -f \"$GIT_DIR/fail-once\" ]; then\n  rm -f \"$GIT_DIR/fail-once\"\n  echo injected publication failure >&2\n  exit 1\nfi\nexit 0\n";
            File.WriteAllText(path, script, Utf8NoBom);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!Directory.Exists(Root)) return;
                foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(Root, true);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("temp cleanup failed: " + ex.Message);
            }
            await Task.CompletedTask;
        }

        private static async Task WriteSeedAsync(string root, string relative, string content)
        {
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content, Utf8NoBom);
        }
    }
}
