using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BotRuntime;

// 同じ受付の外部効果。手段ではなく、代行先・外部保存先に生じる効果で比較する。
static class ExternalEffects
{
    private static JsonNode Canonicalize(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return JsonValue.Create((string?)null)!;
            case JsonObject obj:
            {
                var sorted = new JsonObject();
                foreach (var pair in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                    sorted[pair.Key] = Canonicalize(pair.Value);
                return sorted;
            }
            case JsonArray arr:
            {
                var copy = new JsonArray();
                foreach (var item in arr)
                    copy.Add(Canonicalize(item));
                return copy;
            }
            case JsonValue val when val.TryGetValue<string>(out var s):
                return JsonValue.Create(s.ReplaceLineEndings("\n").Trim())!;
            default:
                return node.DeepClone();
        }
    }

    public static string Key(string kind, JsonObject args)
    {
        string Text(string name) => JsonHelp.RequiredString(args, name).ReplaceLineEndings("\n").Trim();
        return kind switch
        {
            "notion-append" => Text("body"),
            "notion-question" => new JsonArray(Text("target"), Text("question")).ToJsonString(),
            "hatena-save" => Uri.TryCreate(Text("url"), UriKind.Absolute, out var url)
                ? url.AbsoluteUri : throw new RuntimeFailure("decision", "Expected article URL"),
            _ => Canonicalize(args).ToJsonString()
        };
    }

    public static JsonObject? FindDuplicate(JsonArray effects, string kind, JsonObject args)
    {
        var key = Key(kind, args);
        return effects.OfType<JsonObject>().FirstOrDefault(effect =>
            effect["kind"]?.ToString() == kind &&
            effect["status"]?.ToString() is "succeeded" or "unknown" &&
            Key(kind, JsonHelp.RequiredObject(effect, "arguments")) == key);
    }

    public static JsonObject? Duplicate(JsonArray effects, JsonObject? operation)
    {
        if (operation is null) return null;
        var kind = JsonHelp.RequiredString(operation, "capability_id");
        if (!BotCatalog.IsRegisteredWrite(kind) && kind != "native-reply") return null;
        return FindDuplicate(effects, kind, JsonHelp.RequiredObject(operation, "arguments"));
    }

    public static void RecordReceipt(JsonArray effects, JsonObject operation, JsonObject receipt, int step)
    {
        var kind = JsonHelp.RequiredString(operation, "capability_id");
        if (!BotCatalog.IsRegisteredWrite(kind) && kind != "native-reply") return;
        effects.Add((JsonNode)new JsonObject
        {
            ["source"] = "runtime",
            ["kind"] = kind,
            ["arguments"] = operation["arguments"]!.DeepClone(),
            ["status"] = receipt["status"]!.DeepClone(),
            ["operation_id"] = receipt["operation_id"]!.DeepClone(),
            ["evidence"] = $"result-{step}.json"
        });
    }

    public static void RecordAgentEffect(JsonArray effects, int turn, string kind, JsonObject args, string status, string evidence)
    {
        if (status is not ("succeeded" or "unknown" or "failed" or "unavailable"))
            throw new RuntimeFailure("decision", "Invalid external effect status: " + status);
        _ = Key(kind, args);
        if (FindDuplicate(effects, kind, args) is JsonObject existing)
        {
            var prevStatus = existing["status"]?.ToString() ?? "unknown";
            var prevOp = existing["operation_id"]?.ToString();
            var suffix = string.IsNullOrEmpty(prevOp) ? "" : $" (operation_id={prevOp})";
            throw new RuntimeFailure("duplicate_effect",
                $"Duplicate external effect for '{kind}': already recorded with status '{prevStatus}'{suffix}.");
        }
        effects.Add((JsonNode)new JsonObject
        {
            ["source"] = "agent",
            ["turn"] = turn,
            ["kind"] = kind,
            ["arguments"] = args.DeepClone(),
            ["status"] = status,
            ["evidence"] = evidence
        });
    }
}

static class Outreach
{
    private static JsonArray Targets(string body) => new JsonArray(
        Regex.Matches(body, @"https?://[^\s<>\]\)]+|\bN[0-9]{8}-[0-9]+\b")
            .Select(match => match.Value.TrimEnd('。', '、', '，', '．', '.', ',', ';', ':', '!', '?', '！', '？', '」', '』', '）', '】', '〉', '》', '”', '’', '"', '\''))
            .Distinct(StringComparer.Ordinal).Select(target => (JsonNode?)JsonValue.Create(target)).ToArray());

    internal static string ComputeEventId(string remote, string branch, string botId, string eventKey) =>
        "event-" + Hashing.Sha256(new JsonArray(remote, branch, botId, eventKey).ToJsonString());

    internal sealed record EventSnapshot(
        string EventId,
        string Phase,
        int Step,
        string? OperationId,
        JsonObject? Operation,
        string? Outcome,
        string? Trigger,
        string? ReplyTo,
        string? InputText,
        string? GatewaySessionKey,
        string? DeliveryStatus,
        string? DeliveryReference,
        string? Backend,
        string? PrimaryBackend,
        string? PrimaryModel,
        string? PrimaryReasoningEffort,
        string? Model,
        string? ReasoningEffort,
        string? FallbackReason,
        string? AgentFailureCode,
        string? RequestReceivedAtUtc,
        bool RuntimeTurnCommitted,
        JsonArray ExternalEffects);

    private static T WithStateLock<T>(string dir, Func<JsonObject, T> action)
    {
        Directory.CreateDirectory(dir);
        using var guard = new ExclusiveLock(Path.Combine(dir, "state.lock"));
        var statePath = Path.Combine(dir, "state.json");
        var state = File.Exists(statePath) ? JsonHelp.ParseObject(File.ReadAllText(statePath)) : new JsonObject();
        return action(state);
    }

    private static void SaveState(string dir, JsonObject state, string? phase = null)
    {
        if (phase is not null) state["phase"] = phase;
        var statePath = Path.Combine(dir, "state.json");
        File.WriteAllText(statePath + ".tmp", JsonHelp.Write(state));
        File.Move(statePath + ".tmp", statePath, true);
    }

    private static void SaveStateUnderLock(string dir, JsonObject state, string? phase = null) =>
        WithStateLock(dir, _ =>
        {
            SaveState(dir, state, phase);
            return 0;
        });

    internal static EventSnapshot InspectEvent(string dataRoot, string remote, string branch, string botId, string eventKey)
    {
        var root = Path.GetFullPath(dataRoot);
        var id = ComputeEventId(remote, branch, botId, eventKey);
        var dir = Path.Combine(root, "events", id);
        return WithStateLock(dir, state =>
        {
            var statePath = Path.Combine(dir, "state.json");
            if (!File.Exists(statePath))
                return new EventSnapshot(id, "new", 0, null, null, null, null, null, null, null, null, null,
                    null, null, null, null, null, null, null, null, null, false, []);
            var step = state["step"]?.GetValue<int>() ?? 0;
            var phase = state["phase"]?.GetValue<string>() ?? "new";
            var operationId = state["operation_id"]?.GetValue<string>();
            var operation = state["operation"] is JsonObject op ? JsonHelp.CloneObject(op) : null;
            var outcome = state["outcome"]?.GetValue<string>();
            var trigger = state["trigger"]?.GetValue<string>();
            var replyTo = state["reply_to"]?.GetValue<string>();
            var inputPath = Path.Combine(dir, "input.txt");
            var inputText = File.Exists(inputPath) ? File.ReadAllText(inputPath) : null;
            var sessionKey = JsonHelp.OptionalString(state, "gateway_session_key");
            if (string.IsNullOrEmpty(sessionKey))
            {
                var turn = state["turn"]?.GetValue<int>() ?? step;
                if (turn > 0)
                {
                    var sessionPath = Path.Combine(dir, "agent", $"round-{turn}", "gateway-session.txt");
                    if (File.Exists(sessionPath))
                    {
                        var trimmed = File.ReadAllText(sessionPath).Trim();
                        if (!string.IsNullOrEmpty(trimmed)) sessionKey = trimmed;
                    }
                }
            }
            string? deliveryStatus = null;
            string? deliveryReference = null;
            if (step > 0 && operation?["capability_id"]?.GetValue<string>() == "native-reply")
            {
                var receiptPath = Path.Combine(dir, $"receipt-{step}.json");
                if (File.Exists(receiptPath))
                {
                    var receipt = JsonHelp.ParseObject(File.ReadAllText(receiptPath));
                    var status = receipt["status"]?.GetValue<string>();
                    deliveryStatus = status == "succeeded" ? "confirmed" : status;
                    deliveryReference = JsonHelp.OptionalString(receipt, "delivery_reference");
                }
            }
            var effects = new JsonArray();
            if (state["effects"] is JsonArray recordedEffects)
            {
                foreach (var effect in recordedEffects.OfType<JsonObject>())
                {
                    effects.Add((JsonNode)new JsonObject
                    {
                        ["operation_id"] = JsonHelp.OptionalString(effect, "operation_id"),
                        ["kind"] = JsonHelp.OptionalString(effect, "kind"),
                        ["status"] = JsonHelp.OptionalString(effect, "status")
                    });
                }
            }
            return new EventSnapshot(id, phase, step, operationId, operation, outcome, trigger, replyTo, inputText, sessionKey,
                deliveryStatus, deliveryReference, JsonHelp.OptionalString(state, "backend"),
                JsonHelp.OptionalString(state, "primary_backend"), JsonHelp.OptionalString(state, "primary_model"),
                JsonHelp.OptionalString(state, "primary_reasoning_effort"), JsonHelp.OptionalString(state, "model"),
                JsonHelp.OptionalString(state, "reasoning_effort"), JsonHelp.OptionalString(state, "fallback_reason"),
                JsonHelp.OptionalString(state, "agent_failure_code"), JsonHelp.OptionalString(state, "request_received_at_utc"),
                state["runtime_turn_committed"]?.GetValue<bool>() == true, effects);
        });
    }

    private static string NeedFlag(IReadOnlyDictionary<string, string> flags, string key) =>
        flags.TryGetValue(key, out var s) && !string.IsNullOrWhiteSpace(s)
            ? s : throw new RuntimeFailure("usage", "Missing --" + key);

    private static string NeedEventIdFlag(IReadOnlyDictionary<string, string> flags)
    {
        var eventId = NeedFlag(flags, "event-id");
        if (!Regex.IsMatch(eventId, @"\Aevent-[a-f0-9]{64}\z"))
            throw new RuntimeFailure("usage", "Invalid --event-id format.");
        return eventId;
    }

    private static string ResolveScratchFile(string scratchDir, string rawPath)
    {
        var scratchFull = Path.GetFullPath(scratchDir);
        var candidate = Path.IsPathRooted(rawPath)
            ? Path.GetFullPath(rawPath)
            : Path.GetFullPath(Path.Combine(scratchFull, rawPath));
        var relative = Path.GetRelativePath(scratchFull, candidate).Replace('\\', '/');
        if (relative == ".")
            throw new RuntimeFailure("path", "Expected file inside scratch directory.");
        return PathSafety.Combine(scratchFull, relative);
    }

    private static string NeedTextFlagOrFile(string scratchDir, IReadOnlyDictionary<string, string> flags, string textKey, string fileKey)
    {
        if (flags.TryGetValue(fileKey, out var filePath) && !string.IsNullOrWhiteSpace(filePath))
        {
            var resolved = ResolveScratchFile(scratchDir, filePath);
            var text = File.ReadAllText(resolved);
            if (!string.IsNullOrWhiteSpace(text)) return text;
            throw new RuntimeFailure("usage", $"Empty --{fileKey}");
        }
        return NeedFlag(flags, textKey);
    }

    private static JsonObject? OptionalJsonFlagOrFile(string scratchDir, IReadOnlyDictionary<string, string> flags, string inlineKey, string fileKey)
    {
        if (flags.TryGetValue(fileKey, out var path) && !string.IsNullOrWhiteSpace(path))
            return JsonHelp.ParseObject(File.ReadAllText(ResolveScratchFile(scratchDir, path)));
        if (flags.TryGetValue(inlineKey, out var raw) && !string.IsNullOrWhiteSpace(raw))
            return JsonHelp.ParseObject(raw);
        return null;
    }

    private static BotCatalog ResolveCatalogForState(IReadOnlyDictionary<string, string> flags, JsonObject state)
    {
        if (flags.ContainsKey("catalog"))
            return BotCatalog.Resolve(flags);
        var saved = JsonHelp.OptionalString(state, "catalog_path");
        if (!string.IsNullOrWhiteSpace(saved) && File.Exists(saved))
            return BotCatalog.Load(saved);
        return BotCatalog.Resolve(flags);
    }

    private static string? ResolveCatalogPath(IReadOnlyDictionary<string, string> flags)
    {
        if (flags.TryGetValue("catalog", out var p) && !string.IsNullOrWhiteSpace(p))
            return Path.GetFullPath(p);
        var def = Path.Combine(Environment.CurrentDirectory, "bots", "catalog.json");
        return File.Exists(def) ? Path.GetFullPath(def) : null;
    }

    private static async Task<(Dictionary<string, string> Writes, Dictionary<string, string> Bases, List<WorkspaceMemoryMerge> Merges)>
        CollectWorkspaceChangesAsync(BotCatalog catalog, BotDefinition bot, string work, string turnRevision)
    {
        var writableByPath = catalog.Readable(bot)
            .Where(r => r.Writers.Contains(bot.BotId))
            .ToDictionary(r => r.RelativePath.Replace('\\', '/'), StringComparer.Ordinal);
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        static int KindPriority(string kind) => kind switch { "!!" => 3, "D" => 2, _ => 1 };
        void RecordEntry(string rawPath, string kind)
        {
            var normalized = rawPath.Replace('\\', '/');
            if (!entries.TryGetValue(normalized, out var existing) || KindPriority(kind) > KindPriority(existing))
                entries[normalized] = kind;
        }

        var diffResult = await GitProcess.RunAsync(work, "diff", "--name-status", "--no-renames", "-z", turnRevision);
        if (diffResult.Code != 0)
            throw new RuntimeFailure("git", "diff --name-status --no-renames -z\n" + diffResult.Stdout + diffResult.Stderr);
        var diffTokens = diffResult.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < diffTokens.Length;)
        {
            var statusCode = diffTokens[i++];
            if (i >= diffTokens.Length)
                throw new RuntimeFailure("memory_forbidden", "Unexpected git diff token: " + statusCode);
            var firstPath = diffTokens[i++];
            if (statusCode.Length > 0 && statusCode[0] is 'R' or 'C')
            {
                if (i >= diffTokens.Length)
                    throw new RuntimeFailure("memory_forbidden", "Unexpected git diff rename token: " + statusCode);
                RecordEntry(firstPath, "D");
                RecordEntry(diffTokens[i++], "A");
            }
            else if (statusCode.StartsWith('D'))
            {
                RecordEntry(firstPath, "D");
            }
            else
            {
                RecordEntry(firstPath, "M");
            }
        }

        var statusResult = await GitProcess.RunAsync(work, "status", "--porcelain", "-z", "-uall", "--ignored");
        if (statusResult.Code != 0)
            throw new RuntimeFailure("git", "status --porcelain -z -uall --ignored\n" + statusResult.Stdout + statusResult.Stderr);
        var tokens = statusResult.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.Length < 4)
                throw new RuntimeFailure("memory_forbidden", "Unexpected git status token: " + token);
            var xy = token[..2];
            var path = token[3..];
            if (xy[0] is 'R' or 'C' || xy[1] is 'R' or 'C')
            {
                if (i + 1 < tokens.Length)
                    RecordEntry(tokens[++i], "D");
            }
            RecordEntry(path, xy == "!!" ? "!!" : (xy[0] == 'D' || xy[1] == 'D') ? "D" : "M");
        }

        var writes = new Dictionary<string, string>(StringComparer.Ordinal);
        var bases = new Dictionary<string, string>(StringComparer.Ordinal);
        var merges = new List<WorkspaceMemoryMerge>();

        foreach (var (path, kind) in entries.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (kind == "!!")
                throw new RuntimeFailure("memory_forbidden",
                    $"Creating ignored file '{path}' in workspace is not permitted. Write temporary files in scratch/ instead.");
            if (string.Equals(path, $"bots/{bot.BotId}/role.md", StringComparison.Ordinal) ||
                path.EndsWith("/role.md", StringComparison.Ordinal))
                throw new RuntimeFailure("memory_forbidden", $"Editing role file '{path}' in workspace is not permitted.");
            if (!writableByPath.TryGetValue(path, out var resource))
                throw new RuntimeFailure("memory_forbidden",
                    $"Editing or creating '{path}' in workspace is not permitted for bot '{bot.BotId}'. Write temporary files in scratch/ instead.");
            if (kind == "D")
                throw new RuntimeFailure("memory_forbidden", $"Deleting memory resource '{path}' is not permitted.");
            var fullPath = PathSafety.Combine(work, path);
            if (!File.Exists(fullPath))
                throw new RuntimeFailure("memory_forbidden", $"Memory resource '{path}' is missing after edit.");
            var editedText = File.ReadAllText(fullPath).Replace("\r\n", "\n");
            var show = await GitProcess.RunAsync(work, "show", turnRevision + ":" + path);
            var baseText = show.Code == 0 ? show.Stdout.Replace("\r\n", "\n") : null;
            if (baseText != null && string.Equals(editedText, baseText, StringComparison.Ordinal))
                continue;
            writes[path] = editedText;
            if (resource.MergeChatUpdates && baseText != null)
            {
                var (hunks, editedTrailingNewline) = WorkspaceMemoryDiff.Extract(baseText, editedText);
                merges.Add(new WorkspaceMemoryMerge(resource.ResourceId, Hashing.Sha256(baseText), hunks, editedTrailingNewline));
            }
            else
            {
                bases[path] = baseText is null ? "missing" : Hashing.Sha256(baseText);
            }
        }
        return (writes, bases, merges);
    }

    public static async Task<JsonObject> RecordEffectAsync(Dictionary<string, string> flags)
    {
        var root = Path.GetFullPath(NeedFlag(flags, "data-root"));
        var eventId = NeedEventIdFlag(flags);
        var turnToken = NeedFlag(flags, "turn-token");
        var kind = NeedFlag(flags, "kind");
        var status = NeedFlag(flags, "status");
        var dir = Path.Combine(root, "events", eventId);
        var scratchDir = Path.Combine(dir, "scratch");
        var evidence = NeedTextFlagOrFile(scratchDir, flags, "evidence", "evidence-file");
        var args = OptionalJsonFlagOrFile(scratchDir, flags, "arguments-json", "arguments-file")
            ?? (flags.TryGetValue("arguments", out var altArgs) && !string.IsNullOrWhiteSpace(altArgs)
                ? JsonHelp.ParseObject(altArgs)
                : new JsonObject());

        return WithStateLock(dir, state =>
        {
            if (!File.Exists(Path.Combine(dir, "state.json")))
                throw new RuntimeFailure("invalid_state", "Unknown event: " + eventId);
            if (JsonHelp.OptionalString(state, "event_id") is string boundId && !string.Equals(boundId, eventId, StringComparison.Ordinal))
                throw new RuntimeFailure("invalid_state", "Event id mismatch in state.");
            if ((state["phase"]?.GetValue<string>() ?? "new") != "judging" || state["turn_committed"]?.GetValue<bool>() == true)
                throw new RuntimeFailure("invalid_state", "Event is not in an active uncommitted judging turn.");
            if (state["turn_token"]?.GetValue<string>() != turnToken)
                throw new RuntimeFailure("invalid_turn_token", "Turn token does not match the active turn.");
            var turn = state["turn"]?.GetValue<int>() ?? 1;
            var effects = (JsonArray)(state["effects"] ??= new JsonArray());
            ExternalEffects.RecordAgentEffect(effects, turn, kind, args, status, evidence);
            SaveState(dir, state);
            return new JsonObject
            {
                ["ok"] = true,
                ["kind"] = kind,
                ["status"] = status,
                ["effects_count"] = effects.Count
            };
        });
    }

    public static async Task<JsonObject> RequestOperationsAsync(Dictionary<string, string> flags, BotCatalog? catalog = null)
    {
        var root = Path.GetFullPath(NeedFlag(flags, "data-root"));
        var eventId = NeedEventIdFlag(flags);
        var turnToken = NeedFlag(flags, "turn-token");
        var dir = Path.Combine(root, "events", eventId);
        var scratchDir = Path.Combine(dir, "scratch");
        var reason = NeedTextFlagOrFile(scratchDir, flags, "reason", "reason-file").Trim();
        if (string.IsNullOrWhiteSpace(reason))
            throw new RuntimeFailure("decision", "Reason must not be empty.");
        var opsFile = ResolveScratchFile(scratchDir, NeedFlag(flags, "operations-file"));
        var confirmation = OptionalJsonFlagOrFile(scratchDir, flags, "confirmation", "confirmation-file");

        string work;
        string turnRevision;
        BotDefinition bot;
        BotCatalog resolvedCatalog;
        JsonArray operations;

        using (var guard = new ExclusiveLock(Path.Combine(dir, "state.lock")))
        {
            var statePath = Path.Combine(dir, "state.json");
            if (!File.Exists(statePath))
                throw new RuntimeFailure("invalid_state", "Unknown event: " + eventId);
            var state = JsonHelp.ParseObject(File.ReadAllText(statePath));
            if (JsonHelp.OptionalString(state, "event_id") is string boundId && !string.Equals(boundId, eventId, StringComparison.Ordinal))
                throw new RuntimeFailure("invalid_state", "Event id mismatch in state.");
            if ((state["phase"]?.GetValue<string>() ?? "new") != "judging" || state["turn_committed"]?.GetValue<bool>() == true)
                throw new RuntimeFailure("invalid_state", "Event is not in an active uncommitted judging turn.");
            if (state["turn_token"]?.GetValue<string>() != turnToken)
                throw new RuntimeFailure("invalid_turn_token", "Turn token does not match the active turn.");

            resolvedCatalog = catalog ?? ResolveCatalogForState(flags, state);
            bot = resolvedCatalog.GetBot(JsonHelp.RequiredString(state, "bot_id"));
            var trigger = state["trigger"]?.GetValue<string>();
            var allowed = bot.AllowedCapabilities(trigger);
            var parsedNode = JsonNode.Parse(File.ReadAllText(opsFile))
                ?? throw new RuntimeFailure("decision", "Expected a JSON array of operations.");
            operations = parsedNode as JsonArray
                ?? throw new RuntimeFailure("decision", "Expected a JSON array in --operations-file.");
            if (operations.Count == 0)
                throw new RuntimeFailure("decision", "Expected at least one operation in --operations-file; use 'complete' when no operations are needed.");

            var effects = state["effects"] as JsonArray ?? new JsonArray();
            var batchWriteKeys = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < operations.Count; i++)
            {
                var opObj = operations[i] as JsonObject
                    ?? throw new RuntimeFailure("decision", $"Operation at index {i} must be a JSON object.");
                var cap = JsonHelp.RequiredString(opObj, "capability_id");
                var args = JsonHelp.RequiredObject(opObj, "arguments");
                if (!allowed.Contains(cap))
                    throw new RuntimeFailure("capability", "Unexpected capability: " + cap);
                if (cap == "native-reply" && operations.Count != 1)
                    throw new RuntimeFailure("decision", "native-reply cannot be batched with other operations; request preceding operations first and issue native-reply after verifying their results.");
                bool HasText(string key) => args[key] is JsonValue v && v.TryGetValue<string>(out var t) && !string.IsNullOrWhiteSpace(t);
                if (cap == "notion-question" && (!HasText("target") || !HasText("question")))
                    throw new RuntimeFailure("decision", "Expected notion-question target and question text");
                if (cap == "notion-append" && !HasText("body"))
                    throw new RuntimeFailure("decision", "Expected non-empty notion-append body");
                BotCatalog.ValidateArguments(BotCatalog.GetCapability(cap), args);

                var dup = ExternalEffects.Duplicate(effects, opObj);
                if (dup != null)
                {
                    var prevStatus = dup["status"]?.ToString() ?? "unknown";
                    throw new RuntimeFailure("duplicate_effect",
                        $"Operation {i} ('{cap}') duplicates an already recorded external effect (status='{prevStatus}').");
                }
                if (BotCatalog.IsRegisteredWrite(cap) || cap == "native-reply")
                {
                    var dedupToken = cap + "\0" + ExternalEffects.Key(cap, args);
                    if (!batchWriteKeys.Add(dedupToken))
                        throw new RuntimeFailure("duplicate_effect", $"Duplicate write operation '{cap}' within the same batch.");
                }
            }

            work = Path.Combine(dir, "agent", "workspace");
            turnRevision = JsonHelp.RequiredString(state, "turn_revision");
        }

        // Collect git workspace diff cleanly outside state.lock so git CLI isn't run under the lock if slow;
        // then re-verify turn_token/uncommitted under state.lock before committing!
        var (writes, bases, merges) = await CollectWorkspaceChangesAsync(resolvedCatalog, bot, work, turnRevision);

        return WithStateLock(dir, state =>
        {
            if ((state["phase"]?.GetValue<string>() ?? "new") != "judging" || state["turn_committed"]?.GetValue<bool>() == true)
                throw new RuntimeFailure("invalid_state", "Turn state changed before commit.");
            if (state["turn_token"]?.GetValue<string>() != turnToken)
                throw new RuntimeFailure("invalid_turn_token", "Turn token mismatch before commit.");

            var submission = new JsonObject
            {
                ["kind"] = "operations",
                ["turn"] = state["turn"]!.DeepClone(),
                ["reason"] = reason,
                ["operations"] = operations.DeepClone(),
                ["writes"] = JsonSerializer.SerializeToNode(writes, OutreachJson.Default.DictionaryStringString),
                ["bases"] = JsonSerializer.SerializeToNode(bases, OutreachJson.Default.DictionaryStringString),
                ["workspace_merges"] = JsonSerializer.SerializeToNode(merges, OutreachJson.Default.ListWorkspaceMemoryMerge)
            };
            if (confirmation != null) submission["confirmation"] = confirmation.DeepClone();
            state["turn_submission"] = submission;
            state["turn_committed"] = true;
            state["runtime_turn_committed"] = true;
            state["turn_committed_at_utc"] = DateTimeOffset.UtcNow.ToString("O");
            SaveState(dir, state, "turn_committed");
            return new JsonObject
            {
                ["committed"] = true,
                ["kind"] = "operations",
                ["operation_count"] = operations.Count
            };
        });
    }

    public static async Task<JsonObject> CompleteAsync(Dictionary<string, string> flags, BotCatalog? catalog = null)
    {
        var root = Path.GetFullPath(NeedFlag(flags, "data-root"));
        var eventId = NeedEventIdFlag(flags);
        var turnToken = NeedFlag(flags, "turn-token");
        var outcome = NeedFlag(flags, "outcome");
        if (outcome is not ("quiet" or "uncertain" or "updated"))
            throw new RuntimeFailure("decision",
                outcome is "notify" or "operation"
                    ? $"Outcome '{outcome}' dispatches an operation; use 'request-operations' instead."
                    : "Outcome for 'complete' must be quiet, uncertain, or updated.");
        var dir = Path.Combine(root, "events", eventId);
        var scratchDir = Path.Combine(dir, "scratch");
        var reason = NeedTextFlagOrFile(scratchDir, flags, "reason", "reason-file").Trim();
        if (string.IsNullOrWhiteSpace(reason))
            throw new RuntimeFailure("decision", "Reason must not be empty.");
        var confirmation = OptionalJsonFlagOrFile(scratchDir, flags, "confirmation", "confirmation-file");

        string work;
        string turnRevision;
        BotDefinition bot;
        BotCatalog resolvedCatalog;

        using (var guard = new ExclusiveLock(Path.Combine(dir, "state.lock")))
        {
            var statePath = Path.Combine(dir, "state.json");
            if (!File.Exists(statePath))
                throw new RuntimeFailure("invalid_state", "Unknown event: " + eventId);
            var state = JsonHelp.ParseObject(File.ReadAllText(statePath));
            if (JsonHelp.OptionalString(state, "event_id") is string boundId && !string.Equals(boundId, eventId, StringComparison.Ordinal))
                throw new RuntimeFailure("invalid_state", "Event id mismatch in state.");
            if ((state["phase"]?.GetValue<string>() ?? "new") != "judging" || state["turn_committed"]?.GetValue<bool>() == true)
                throw new RuntimeFailure("invalid_state", "Event is not in an active uncommitted judging turn.");
            if (state["turn_token"]?.GetValue<string>() != turnToken)
                throw new RuntimeFailure("invalid_turn_token", "Turn token does not match the active turn.");

            resolvedCatalog = catalog ?? ResolveCatalogForState(flags, state);
            bot = resolvedCatalog.GetBot(JsonHelp.RequiredString(state, "bot_id"));
            work = Path.Combine(dir, "agent", "workspace");
            turnRevision = JsonHelp.RequiredString(state, "turn_revision");
        }

        var (writes, bases, merges) = await CollectWorkspaceChangesAsync(resolvedCatalog, bot, work, turnRevision);

        return WithStateLock(dir, state =>
        {
            if ((state["phase"]?.GetValue<string>() ?? "new") != "judging" || state["turn_committed"]?.GetValue<bool>() == true)
                throw new RuntimeFailure("invalid_state", "Turn state changed before commit.");
            if (state["turn_token"]?.GetValue<string>() != turnToken)
                throw new RuntimeFailure("invalid_turn_token", "Turn token mismatch before commit.");

            var submission = new JsonObject
            {
                ["kind"] = "complete",
                ["turn"] = state["turn"]!.DeepClone(),
                ["outcome"] = outcome,
                ["reason"] = reason,
                ["writes"] = JsonSerializer.SerializeToNode(writes, OutreachJson.Default.DictionaryStringString),
                ["bases"] = JsonSerializer.SerializeToNode(bases, OutreachJson.Default.DictionaryStringString),
                ["workspace_merges"] = JsonSerializer.SerializeToNode(merges, OutreachJson.Default.ListWorkspaceMemoryMerge)
            };
            if (confirmation != null) submission["confirmation"] = confirmation.DeepClone();
            state["turn_submission"] = submission;
            state["turn_committed"] = true;
            state["runtime_turn_committed"] = true;
            state["turn_committed_at_utc"] = DateTimeOffset.UtcNow.ToString("O");
            SaveState(dir, state, "turn_committed");
            return new JsonObject
            {
                ["committed"] = true,
                ["kind"] = "complete",
                ["outcome"] = outcome
            };
        });
    }

    private static (string? Agent, string? Model) ReadOpenClawConfig(string root, string botId)
    {
        var modelConfig = Path.Combine(root, "openclaw-models.json");
        if (!File.Exists(modelConfig)) return (null, null);
        var models = JsonHelp.ParseObject(File.ReadAllText(modelConfig));
        var configuredAgent = JsonHelp.OptionalString(models, "default_agent");
        string? configuredModel = null;
        void ReadNode(JsonNode entry)
        {
            if (entry is JsonValue val && val.TryGetValue<string>(out var modelStr))
                configuredModel = modelStr;
            else if (entry is JsonObject obj)
            {
                configuredAgent = JsonHelp.OptionalString(obj, "agent") ?? configuredAgent;
                configuredModel = JsonHelp.OptionalString(obj, "model") ?? configuredModel;
            }
        }
        if (models["bots"] is JsonObject botsObj && botsObj[botId] is JsonNode botEntry)
            ReadNode(botEntry);
        else if (models[botId] is JsonNode topEntry)
            ReadNode(topEntry);
        return (configuredAgent, configuredModel);
    }

    private static string DeterministicUuid(string material)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        Span<byte> bytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(bytes);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes).ToString("D");
    }

    private static async Task<string?> ReadAtRevisionAsync(string repo, string revision, string relativePath)
    {
        var show = await GitProcess.RunAsync(repo, "show", revision + ":" + relativePath);
        return show.Code == 0 ? show.Stdout.Replace("\r\n", "\n") : null;
    }

    public static async Task<JsonObject> RunAsync(string command, Dictionary<string, string> flags,
        Func<string, Task<AgentRun>>? launch = null, BotCatalog? catalog = null)
    {
        catalog ??= BotCatalog.Resolve(flags);
        var root = Path.GetFullPath(NeedFlag(flags, "data-root"));
        var bot = catalog.GetBot(NeedFlag(flags, "bot"));
        var branch = flags.GetValueOrDefault("branch", "main");
        var remote = NeedFlag(flags, "remote");
        var id = ComputeEventId(remote, branch, bot.BotId, NeedFlag(flags, "event"));
        var dir = Path.Combine(root, "events", id);
        var cache = Path.Combine(root, "cache");
        var agentRoot = Path.Combine(dir, "agent");
        var work = Path.Combine(agentRoot, "workspace");
        var scratchDir = Path.Combine(dir, "scratch");
        var prefix = $"bots/{bot.BotId}/events/{id}/";
        var publisher = new Publisher(catalog, root, remote, branch, null);

        Directory.CreateDirectory(dir);
        using var driverLock = new ExclusiveLock(Path.Combine(dir, "driver.lock"));
        var state = WithStateLock(dir, s => s);

        string Phase() => state["phase"]?.GetValue<string>() ?? "new";
        void Save(string phase) => SaveStateUnderLock(dir, state, phase);
        static AgentProfile? ActiveProfile(JsonObject current)
        {
            var provider = JsonHelp.OptionalString(current, "backend");
            return provider is "codex" or "github-copilot"
                ? new AgentProfile(provider, JsonHelp.OptionalString(current, "model"), JsonHelp.OptionalString(current, "reasoning_effort"))
                : null;
        }
        static AgentProfile? FallbackProfile(JsonObject current)
        {
            var provider = JsonHelp.OptionalString(current, "fallback_backend");
            return provider is "codex" or "github-copilot"
                ? new AgentProfile(provider, JsonHelp.OptionalString(current, "fallback_model"), JsonHelp.OptionalString(current, "fallback_reasoning_effort"))
                : null;
        }
        void SaveAgentLog(string provider, int turn, AgentRun run)
        {
            File.WriteAllText(Path.Combine(dir, $"agent-{turn}-{provider}.log"), run.Stdout + "\n" + run.Stderr);
            File.WriteAllText(Path.Combine(dir, $"agent-{turn}.log"), run.Stdout + "\n" + run.Stderr);
        }
        AgentProfile? SelectFallback(int turn, string provider) => WithStateLock(dir, latest =>
        {
            state = latest;
            var eligible = turn == 1
                && latest["phase"]?.GetValue<string>() == "judging"
                && latest["turn_committed"]?.GetValue<bool>() != true
                && latest["backend"]?.GetValue<string>() == provider
                && latest["primary_backend"]?.GetValue<string>() == provider
                && (latest["turn"]?.GetValue<int>() ?? 1) == 1
                && (latest["step"]?.GetValue<int>() ?? 0) == 0
                && latest["operation"] is null
                && ((latest["effects"] as JsonArray)?.Count ?? 0) == 0;
            var fallback = eligible ? FallbackProfile(latest) : null;
            if (fallback is null) return null;
            latest["backend"] = fallback.Provider;
            latest["model"] = fallback.Model;
            latest["reasoning_effort"] = fallback.ReasoningEffort;
            latest["fallback_reason"] = "usage_limit_exceeded_before_work";
            SaveState(dir, latest);
            return fallback;
        });
        string AgentFailureCode(string? provider, AgentRun run) => run.TimedOut
            ? "agent_timeout"
            : provider is not null && AgentAdapter.IsQuotaRejectedBeforeWork(provider, run)
                ? "quota_exhausted"
                : "agent_failed";
        JsonObject Status() => new()
        {
            ["status"] = Phase(),
            ["operation_id"] = state["operation_id"]?.DeepClone(),
            ["outcome"] = state["outcome"]?.DeepClone()
        };

        async Task<JsonObject> Continue()
        {
            var action = state["operation"] as JsonObject;
            var after = state["after"]?.GetValue<string>();
            if (after == "think")
            {
                if (state["duplicate_count"]?.GetValue<int>() >= 3)
                {
                    Save("duplicate_limit");
                    throw new RuntimeFailure("duplicate_limit", "Repeated duplicate write; inspect the original effect");
                }
                return await Think();
            }
            if (after == "dispatch" && action != null)
            {
                Save("waiting");
                return new JsonObject
                {
                    ["status"] = "execute",
                    ["operation_id"] = state["operation_id"]!.DeepClone(),
                    ["operation"] = action.DeepClone()
                };
            }
            Save("finished");
            return Status();
        }

        async Task<JsonObject> Publish()
        {
            var request = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(dir, "publication.json")), OutreachJson.Default.PublishRequest)!;
            await publisher.PublishAsync(request);
            if (command == "publish" && state["after"]?.ToString() != "finish")
            {
                Save("ready");
                return Status();
            }
            return await Continue();
        }

        async Task<JsonObject> Prepare(Dictionary<string, string> writes, Dictionary<string, string> bases,
            List<WorkspaceMemoryMerge>? workspaceMerges, string after, string kind)
        {
            var tx = $"{id}-{state["step"]?.GetValue<int>() ?? 0}-{kind}";
            var hash = Hashing.Sha256(JsonSerializer.Serialize(writes, OutreachJson.Default.DictionaryStringString));
            writes[$"runtime/publications/{tx}.json"] = new JsonObject { ["content_hash"] = hash }.ToJsonString();
            var request = new PublishRequest(id, tx, hash, writes, bases, null,
                workspaceMerges is { Count: > 0 } ? workspaceMerges : null);
            File.WriteAllText(Path.Combine(dir, "publication.json"), JsonSerializer.Serialize(request, OutreachJson.Default.PublishRequest));
            state["after"] = after;
            Save("publishing");
            return await Publish();
        }

        async Task<JsonObject> CommitTurnSubmissionAsync()
        {
            var submission = state["turn_submission"] as JsonObject
                ?? throw new RuntimeFailure("invalid_state", "Turn was committed without turn_submission payload.");
            var turn = submission["turn"]?.GetValue<int>() ?? (state["turn"]?.GetValue<int>() ?? 1);
            var turnKind = JsonHelp.RequiredString(submission, "kind");
            var reason = JsonHelp.RequiredString(submission, "reason");
            var writes = JsonSerializer.Deserialize(submission["writes"]!, OutreachJson.Default.DictionaryStringString)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
            var bases = JsonSerializer.Deserialize(submission["bases"]!, OutreachJson.Default.DictionaryStringString)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
            var merges = submission["workspace_merges"] is JsonNode mergeNode
                ? JsonSerializer.Deserialize(mergeNode, OutreachJson.Default.ListWorkspaceMemoryMerge) ?? []
                : [];
            var input = File.ReadAllText(Path.Combine(dir, "input.txt"));
            if (turn == 1) writes[prefix + "input.txt"] = input;
            var revision = JsonHelp.OptionalString(state, "turn_revision") ?? await publisher.SnapshotAsync();

            if (submission["confirmation"] is JsonObject confirmation && bot.Outreach && state["trigger"]?.ToString() == "chat")
                await RecordAcknowledgementAsync(confirmation, state["reply_to"]?.ToString(), bot.BotId, id, input, cache, revision, prefix, writes, bases);

            var currentStep = state["step"]?.GetValue<int>() ?? 0;
            if (turnKind == "complete")
            {
                var outcome = JsonHelp.RequiredString(submission, "outcome");
                var decisionStep = currentStep + 1;
                state["step"] = decisionStep;
                state["operation"] = null;
                state["operation_id"] = null;
                state["outcome"] = outcome;
                state["pending_operations"] = new JsonArray();
                state["staged_results"] = new JsonArray();
                var turnRecord = new JsonObject
                {
                    ["turn"] = turn,
                    ["outcome"] = outcome,
                    ["reason"] = reason
                };
                writes[prefix + $"turn-{turn}.json"] = turnRecord.ToJsonString();
                writes[prefix + $"decision-{decisionStep}.json"] = turnRecord.ToJsonString();
                state.Remove("turn_submission");
                return await Prepare(writes, bases, merges, "finish", $"turn-{turn}");
            }

            // turnKind == "operations"
            var ops = JsonHelp.RequiredArray(submission, "operations");
            var assigned = new List<(int Step, string OpId, JsonObject Op)>(ops.Count);
            for (var i = 0; i < ops.Count; i++)
            {
                var opStep = currentStep + 1 + i;
                var opId = $"{id}-{opStep}";
                var opObj = JsonHelp.CloneObject((JsonObject)ops[i]!);
                var cap = JsonHelp.RequiredString(opObj, "capability_id");
                assigned.Add((opStep, opId, opObj));
                writes[prefix + $"decision-{opStep}.json"] = new JsonObject
                {
                    ["turn"] = turn,
                    ["outcome"] = cap == "native-reply" ? "notify" : "operation",
                    ["reason"] = reason,
                    ["operation"] = opObj.DeepClone()
                }.ToJsonString();
            }

            writes[prefix + $"turn-{turn}.json"] = new JsonObject
            {
                ["turn"] = turn,
                ["reason"] = reason,
                ["operations"] = new JsonArray(assigned.Select(item => (JsonNode)new JsonObject
                {
                    ["step"] = item.Step,
                    ["operation_id"] = item.OpId,
                    ["operation"] = item.Op.DeepClone()
                }).ToArray())
            }.ToJsonString();

            var replyItem = assigned.FirstOrDefault(item => item.Op["capability_id"]?.GetValue<string>() == "native-reply");
            if (replyItem.Op is not null && bot.Outreach)
            {
                var owners = new[] { bot.BotId }.Concat(bot.PeerBots).Distinct(StringComparer.Ordinal);
                foreach (var owner in owners)
                {
                    foreach (var file in new[] { "history.md", "outreach-attempts.jsonl" })
                    {
                        var relative = $"bots/{owner}/{file}";
                        if (bases.ContainsKey(relative) || writes.ContainsKey(relative)) continue;
                        var existing = await ReadAtRevisionAsync(cache, revision, relative);
                        bases[relative] = existing is null ? "missing" : Hashing.Sha256(existing);
                    }
                }
                var attemptPath = $"bots/{bot.BotId}/outreach-attempts.jsonl";
                var priorAttempts = await ReadAtRevisionAsync(cache, revision, attemptPath);
                bases[attemptPath] = priorAttempts is null ? "missing" : Hashing.Sha256(priorAttempts);
                var body = JsonHelp.RequiredString(JsonHelp.RequiredObject(replyItem.Op, "arguments"), "body");
                var attempt = new JsonObject
                {
                    ["operation_id"] = replyItem.OpId,
                    ["targets"] = Targets(body),
                    ["decision"] = prefix + $"decision-{replyItem.Step}.json",
                    ["body_sha256"] = Hashing.Sha256(body)
                };
                writes[attemptPath] = (priorAttempts ?? "") + attempt.ToJsonString() + "\n";
            }

            var first = assigned[0];
            var firstCap = JsonHelp.RequiredString(first.Op, "capability_id");
            state["step"] = first.Step;
            state["operation_id"] = first.OpId;
            state["operation"] = first.Op.DeepClone();
            state["outcome"] = assigned.Count == 1 && firstCap == "native-reply" ? "notify" : "operation";
            state["pending_operations"] = new JsonArray(assigned.Skip(1).Select(item => (JsonNode)new JsonObject
            {
                ["step"] = item.Step,
                ["operation_id"] = item.OpId,
                ["operation"] = item.Op.DeepClone()
            }).ToArray());
            state["staged_results"] = new JsonArray();
            state.Remove("turn_submission");
            return await Prepare(writes, bases, merges, "dispatch", $"turn-{turn}");
        }

        async Task<JsonObject> Think()
        {
            var turn = state["turn"]?.GetValue<int>() ?? 0;
            if (Phase() != "preparing")
            {
                turn++;
                state["turn"] = turn;
            }
            state["runtime_turn_committed"] = false;
            Save("preparing");

            var round = Path.Combine(agentRoot, $"round-{turn}");
            Directory.CreateDirectory(round);
            Directory.CreateDirectory(scratchDir);
            var revision = await publisher.SnapshotAsync();
            File.WriteAllText(Path.Combine(round, "revision.txt"), revision);
            if (!Directory.Exists(work))
                await GitProcess.RequiredAsync(cache, "worktree", "add", "--detach", work, revision);
            else
            {
                await GitProcess.RequiredAsync(work, "checkout", "--detach", "--force", revision);
                await GitProcess.RequiredAsync(work, "clean", "-fdx");
            }

            var input = File.ReadAllText(Path.Combine(dir, "input.txt"));
            var resources = catalog.Readable(bot);
            var role = $"bots/{bot.BotId}/role.md";
            var allowed = bot.AllowedCapabilities(state["trigger"]?.ToString());
            var capabilityGuides = string.Join("\n", allowed.Select(capId => $"- {capId}: {catalog.DescribeCapability(bot, capId)}"));
            var cli = AgentAdapter.BuildRuntimeCommand();
            var gateway = state["backend"]?.ToString() == "openclaw";
            var sessionKey = JsonHelp.OptionalString(state, "gateway_session_key") ?? $"agent:daily-chat:bot-runtime:{id}";
            if (gateway)
                File.WriteAllText(Path.Combine(round, "gateway-session.txt"), sessionKey + Environment.NewLine);

            var turnToken = Guid.NewGuid().ToString("N");
            state["turn_token"] = turnToken;
            state["turn_committed"] = false;
            state["turn_revision"] = revision;
            state["phase"] = "judging";
            Save("judging");

            string WorkPath(string rel) => Path.Combine(work, rel.Replace('/', Path.DirectorySeparatorChar));
            var effects = (JsonArray?)state["effects"]?.DeepClone() ?? new JsonArray();
            var completedBatchPaths = state["last_batch_result_paths"] as JsonArray ?? new JsonArray();
            var completedList = completedBatchPaths.Select(n => "- " + WorkPath(n!.GetValue<string>())).ToArray();
            var historyOwners = bot.Outreach
                ? new[] { bot.BotId }.Concat(bot.PeerBots).Distinct(StringComparer.Ordinal).ToArray()
                : [];
            var referenceList = catalog.ReferencePaths(bot, work).Select(WorkPath).ToArray();
            var resourceList = resources.Select(r =>
            {
                var mode = r.Writers.Contains(bot.BotId) ? "更新可" : "読取専用";
                return $"- {r.ResourceId} ({mode}): {WorkPath(r.RelativePath)}";
            });

            var duplicateNote = state["duplicate"] is JsonObject prevDup
                ? $"注意: 直前ターンで重複外部効果が検出されました: {prevDup.ToJsonString()}。既に成功または成否不明の効果は繰り返さないでください。\n"
                : "";

            string prompt;
            if (turn == 1)
            {
                var historySection = bot.Outreach
                    ? $"履歴・試行記録（既知対象と新規情報の区別に参照。送達未確認は紹介済みとせず無反応は中立）:\n" +
                      string.Join("\n", historyOwners.Select(o => $"- {WorkPath($"bots/{o}/history.md")}, {WorkPath($"bots/{o}/outreach-attempts.jsonl")}")) + "\n"
                    : "";
                var refSection = referenceList.Length > 0
                    ? "参考資料:\n" + string.Join("\n", referenceList.Select(p => "- " + p)) + "\n"
                    : "";
                prompt = $"""
                    あなたは {bot.BotId} の判断・調査担当。Bot の正式な役割定義・永続的な業務記憶の正本はこの Git worktree ({work}) です。
                    ※ Gateway 既定の個人エージェントワークスペース（SOUL.md / MEMORY.md / AGENTS.md 等）を、この Bot の正式な役割定義や永続的な業務記憶の保存先として代用しないでください。一方で、調査・情報収集・補助参照のための外部ツール、Skill、ローカル CLI、worktree 外の資料参照や作業用スクリプトの利用は制限しません（あなたの環境の能力・権限に委ねます）。
                    {AgentAdapter.TaskBoundary}
                    役割定義: {WorkPath(role)}
                    まず役割定義と必要な記憶・過去受付（{WorkPath(prefix)} 配下や同フォルダ内の他イベント）を自分のツールで直接読み、調査・判断してください。役割内の旧 `memory_updates` やテキスト項目形式の指示は、下記の現行手順に読み替えます。

                    記憶資源（Runtime が Git へ公開する変更は、この worktree 内の「更新可」資源への編集のみです。worktree 内の role.md・他資源の変更や一時ファイルの残置は memory_forbidden で拒否されます）:
                    {string.Join("\n", resourceList)}
                    {historySection}{refSection}Runtime コマンド用ファイル（--operations-file 等）や作業用の一時ファイルは worktree 外の scratch フォルダを利用してください:
                    {scratchDir}

                    トリガー: {state["trigger"]}
                    返信先 operation_id (reply_to): {state["reply_to"] ?? "(none)"}
                    今回の入力原文 ({WorkPath(prefix + "input.txt")} 予定):
                    {input}

                    記録済み外部効果: {effects.ToJsonString()}
                    {duplicateNote}調査・書込みは許可範囲で直接行い、起動元固有の機能が必要な場合だけ代行を依頼してください。代行可能な能力（{string.Join(", ", allowed)}）:
                    {capabilityGuides}

                    ■ ターン終了プロトコル（必須）
                    あなた自身が外部書込み（Notion/Hatena/外部送信等）を直接実行する場合は、実行前に上記の記録済み外部効果と保存先を確認して既成功（succeeded）または成否不明（unknown）の効果を繰り返さないようにし、実行・結果確認後に {scratchDir}{Path.DirectorySeparatorChar}effect-args.json へ引数 JSON を書き出し次を記録してください（未確認は unknown）:
                    {cli} record-effect --data-root "{root}" --event-id "{id}" --turn-token "{turnToken}" --kind "<kind>" --arguments-file "{scratchDir}{Path.DirectorySeparatorChar}effect-args.json" --status "<succeeded|unknown|failed|unavailable>" --evidence "<確認根拠>"

                    次のいずれかで必ずこのターンを確定してから終了してください（テキスト応答だけでは判断確定になりません）:
                    1. 代行操作（検索・確認・記録・返信）を依頼する場合（結果に依存しない複数の調査・記録操作は1配列でまとめて依頼可。他の操作の結果によって実施要否や報告内容が変わる操作は実結果を受け取った次ターンで依頼すること。特に本人への最終返信 native-reply は他操作と同時にまとめず、先行操作の実結果を確認した後に単独1件で依頼してください。未確認や失敗した操作を反映済みと報告しないこと）:
                       {scratchDir}{Path.DirectorySeparatorChar}ops-turn-{turn}.json に JSON配列 {"""[{"capability_id":"...","arguments":{...}}]"""} を書き出し、次を実行:
                       {cli} request-operations --data-root "{root}" --event-id "{id}" --turn-token "{turnToken}" --reason "<判断理由>" --operations-file "{scratchDir}{Path.DirectorySeparatorChar}ops-turn-{turn}.json"
                    2. これ以上代行せず記憶更新または見送り・保留で完了する場合（outcome は quiet / uncertain / updated のいずれか。返信なら 1 の request-operations で native-reply を単独依頼）:
                       {cli} complete --data-root "{root}" --event-id "{id}" --turn-token "{turnToken}" --outcome "<quiet|uncertain|updated>" --reason "<判断理由>"

                    過去の prepared 返信への明確な受領確認証拠がある場合のみ、--confirmation-file "{scratchDir}{Path.DirectorySeparatorChar}confirmation.json"（operation_id, body_sha256, source_quote, body_quote）を付けられます。
                    確認コマンドがエラー（重複・権限外編集など）を返した場合は、その場で原因を解消してから再度実行してください。
                    """;
            }
            else
            {
                var resultsBlock = completedList.Length > 0
                    ? string.Join("\n", completedList)
                    : $"- {WorkPath(prefix)} の最新 result-*.json を参照";
                prompt = $"""
                    [継続ターン {turn}] 依頼した操作の結果が確定し、最新状態が worktree ({work} / revision {revision}) に反映されました。
                    今回の turn_token: {turnToken}

                    新しく確定した結果ファイル（worktree 内の絶対パスを直接読んで確認してください）:
                    {resultsBlock}

                    最新の記録済み外部効果: {effects.ToJsonString()}
                    {duplicateNote}記憶を更新する場合は更新可の資源だけを {work} 配下で直接編集し、Runtime 用・作業用の一時ファイルは {scratchDir} に置いてください（外部ツール・参照の利用は制限しません。直接外部書込みを行う場合は事前に記録済み外部効果を確認し、既成功・成否不明の効果を繰り返さないこと）。
                    判断後、必ず同じイベントID・新しい `--turn-token "{turnToken}"` で次を実行してターンを確定してください:
                    - 追加の代行や本人への返信（結果に依存する後続操作や `native-reply` は結果確認後に依頼し、`native-reply` は単独1件でのみ依頼可。実結果で成否を確認できた内容だけを伝え、失敗・未確認を反映済みと報告しないこと）を依頼する場合:
                      {cli} request-operations --data-root "{root}" --event-id "{id}" --turn-token "{turnToken}" --reason "<判断理由>" --operations-file "{scratchDir}{Path.DirectorySeparatorChar}ops-turn-{turn}.json"
                    - 完了する場合（outcome: quiet / uncertain / updated）:
                      {cli} complete --data-root "{root}" --event-id "{id}" --turn-token "{turnToken}" --outcome "<quiet|uncertain|updated>" --reason "<判断理由>"
                    """;
            }

            File.WriteAllText(Path.Combine(round, "input.txt"), input);
            var promptPath = Path.Combine(round, "prompt.md");
            File.WriteAllText(promptPath, prompt);

            var openclawAgent = JsonHelp.OptionalString(state, "openclaw_agent") ?? "daily-chat";
            var grokSessionId = JsonHelp.OptionalString(state, "grok_session_id");
            var selectedProfile = ActiveProfile(state);
            var agent = launch != null
                ? await launch(round)
                : selectedProfile is not null
                    ? await AgentAdapter.LaunchConfiguredAgentAsync(selectedProfile, work, promptPath)
                    : gateway
                        ? await AgentAdapter.LaunchOpenClawAsync(work, promptPath, sessionKey, openclawAgent,
                            state["openclaw_model"]?.GetValue<string>(), state["timeout_seconds"]?.GetValue<int>())
                        : await AgentAdapter.LaunchGrokAsync(work, promptPath, grokSessionId, state["max_turns"]?.GetValue<int>());

            SaveAgentLog(selectedProfile?.Provider ?? JsonHelp.OptionalString(state, "backend") ?? "agent", turn, agent);
            if (selectedProfile is not null
                && AgentAdapter.IsQuotaRejectedBeforeWork(selectedProfile.Provider, agent)
                && SelectFallback(turn, selectedProfile.Provider) is AgentProfile fallback)
            {
                selectedProfile = fallback;
                agent = launch != null
                    ? await launch(round)
                    : await AgentAdapter.LaunchConfiguredAgentAsync(fallback, work, promptPath);
                SaveAgentLog(fallback.Provider, turn, agent);
            }

            var committed = WithStateLock(dir, latest =>
            {
                state = latest;
                var isCommitted = state["turn_committed"]?.GetValue<bool>() == true;
                state.Remove("turn_token");
                state["turn_committed"] = false;
                if (!isCommitted)
                {
                    if (agent.ExitCode != 0 || agent.TimedOut)
                    {
                        state["exit_code"] = agent.ExitCode;
                        state["timed_out"] = agent.TimedOut;
                        state["agent_failure_code"] = AgentFailureCode(selectedProfile?.Provider, agent);
                        SaveState(dir, state, "agent_failed");
                    }
                    else
                    {
                        SaveState(dir, state, "decision_missing");
                    }
                }
                else
                {
                    SaveState(dir, state);
                }
                return isCommitted;
            });

            if (!committed)
            {
                var failedPhase = Phase();
                throw failedPhase == "agent_failed"
                    ? new RuntimeFailure(JsonHelp.OptionalString(state, "agent_failure_code") ?? "agent_failed", "Selected agent failed; diagnostics are retained in " + dir)
                    : new RuntimeFailure("decision", "Agent finished without committing turn via request-operations or complete; see " + dir);
            }

            return await CommitTurnSubmissionAsync();
        }

        if (command == "publish")
            return Phase() == "publishing" ? await Publish() : Status();

        if (command == "start")
        {
            var trigger = NeedFlag(flags, "trigger");
            var input = File.ReadAllText(NeedFlag(flags, "text-file"));
            if (Phase() != "new")
            {
                if (flags.TryGetValue("backend", out var requested)
                    && requested != (JsonHelp.OptionalString(state, "primary_backend") ?? state["backend"]?.ToString() ?? "grok"))
                    throw new RuntimeFailure("event_conflict", "Event already uses a different backend");
                foreach (var (flag, property) in new[]
                {
                    ("model", "primary_model"), ("reasoning-effort", "primary_reasoning_effort"),
                    ("fallback-backend", "fallback_backend"), ("fallback-model", "fallback_model"),
                    ("fallback-reasoning-effort", "fallback_reasoning_effort")
                })
                    if (flags.TryGetValue(flag, out var value)
                        && value != (JsonHelp.OptionalString(state, property) ?? ""))
                        throw new RuntimeFailure("event_conflict", "Event already uses a different agent profile");
                if (state["trigger"]?.ToString() != trigger || state["reply_to"]?.ToString() != flags.GetValueOrDefault("reply-to")
                    || File.ReadAllText(Path.Combine(dir, "input.txt")) != input)
                    throw new RuntimeFailure("event_conflict", "Event already contains a different input");
                if (Phase() == "turn_committed")
                    return await CommitTurnSubmissionAsync();
                if (Phase() == "publishing")
                    return await Publish();
                if (Phase() == "preparing")
                    return await Think();
                if (Phase() == "ready")
                    return await Continue();
                if (Phase() == "judging")
                {
                    Save("interrupted_judgment");
                    throw new RuntimeFailure("interrupted_judgment", "Agent turn was interrupted without committing.");
                }
                return Status();
            }

            var backend = flags.GetValueOrDefault("backend", "grok");
            if (backend is not ("grok" or "openclaw" or "codex" or "github-copilot"))
                throw new RuntimeFailure("usage", "Expected --backend grok, openclaw, codex, or github-copilot");
            var directCli = backend is "codex" or "github-copilot";
            if (backend == "openclaw" && flags.ContainsKey("max-turns"))
                throw new RuntimeFailure("usage", "--max-turns applies to the Grok CLI");
            if (directCli && flags.ContainsKey("max-turns"))
                throw new RuntimeFailure("usage", "--max-turns does not apply to configured CLI agents");

            var (configuredAgent, configuredModel) = backend == "openclaw" ? ReadOpenClawConfig(root, bot.BotId) : (null, null);
            if (directCli)
            {
                var plan = bot.AgentPlan ?? throw new RuntimeFailure("agent_config", "This Bot has no configured direct CLI agent profile.");
                var expectedPrimary = plan.Primary;
                var expectedSecondary = plan.Secondary;
                if (expectedPrimary.Provider != backend
                    || flags.GetValueOrDefault("model", "") != (expectedPrimary.Model ?? "")
                    || flags.GetValueOrDefault("reasoning-effort", "") != (expectedPrimary.ReasoningEffort ?? "")
                    || flags.GetValueOrDefault("fallback-backend", "") != (expectedSecondary?.Provider ?? "")
                    || flags.GetValueOrDefault("fallback-model", "") != (expectedSecondary?.Model ?? "")
                    || flags.GetValueOrDefault("fallback-reasoning-effort", "") != (expectedSecondary?.ReasoningEffort ?? ""))
                    throw new RuntimeFailure("agent_config", "Requested CLI settings do not match the Bot catalog profile.");
            }
            var openclawAgent = flags.GetValueOrDefault("openclaw-agent")
                ?? Environment.GetEnvironmentVariable("BOT_OPENCLAW_AGENT")
                ?? configuredAgent
                ?? "daily-chat";
            if (string.IsNullOrWhiteSpace(openclawAgent)) openclawAgent = "daily-chat";
            if (!string.IsNullOrWhiteSpace(configuredModel))
                state["openclaw_model"] = configuredModel;
            if (backend == "openclaw")
            {
                state["openclaw_agent"] = openclawAgent;
                state["gateway_session_key"] = $"agent:{openclawAgent}:bot-runtime:{id}";
            }
            else
            {
                state["grok_session_id"] = DeterministicUuid($"grok-session:{id}");
            }

            state["backend"] = backend;
            state["primary_backend"] = backend;
            state["model"] = flags.GetValueOrDefault("model", configuredModel ?? "");
            state["reasoning_effort"] = flags.GetValueOrDefault("reasoning-effort", "");
            state["primary_model"] = flags.GetValueOrDefault("model", "");
            state["primary_reasoning_effort"] = flags.GetValueOrDefault("reasoning-effort", "");
            state["fallback_backend"] = flags.GetValueOrDefault("fallback-backend", "");
            state["fallback_model"] = flags.GetValueOrDefault("fallback-model", "");
            state["fallback_reasoning_effort"] = flags.GetValueOrDefault("fallback-reasoning-effort", "");
            var receivedAt = flags.GetValueOrDefault("request-received-at-utc", DateTimeOffset.UtcNow.ToString("O"));
            if (!Regex.IsMatch(receivedAt, @"(?:[zZ]|[+-]\d{2}:\d{2})\z")
                || !DateTimeOffset.TryParse(receivedAt, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var receivedAtUtc))
                throw new RuntimeFailure("usage", "Invalid --request-received-at-utc timestamp");
            state["request_received_at_utc"] = receivedAtUtc.ToUniversalTime().ToString("O");
            state["bot_id"] = bot.BotId;
            state["event_id"] = id;
            state["remote"] = remote;
            state["branch"] = branch;
            if (ResolveCatalogPath(flags) is string catPath)
                state["catalog_path"] = catPath;

            if (flags.TryGetValue("timeout-seconds", out var seconds))
            {
                if (backend != "openclaw" || !int.TryParse(seconds, out var timeout) || timeout < 1)
                    throw new RuntimeFailure("usage", "Expected positive --timeout-seconds for OpenClaw");
                state["timeout_seconds"] = timeout;
            }
            if (flags.Keys.Any(key => key is "model" or "reasoning-effort" or "fallback-backend" or "fallback-model" or "fallback-reasoning-effort")
                && !directCli)
                throw new RuntimeFailure("usage", "Agent profile options require --backend codex or github-copilot");
            state["trigger"] = trigger;
            if (flags.TryGetValue("max-turns", out var budget))
            {
                if (!int.TryParse(budget, out var turns) || turns < 1) throw new RuntimeFailure("usage", "Expected positive --max-turns");
                state["max_turns"] = turns;
            }
            state["reply_to"] = flags.GetValueOrDefault("reply-to");
            File.WriteAllText(Path.Combine(dir, "input.txt"), input);
            SaveStateUnderLock(dir, state);
            return await Think();
        }

        if (command != "result")
            throw new RuntimeFailure("usage", "Unsupported Outreach command: " + command);

        var receipt = JsonHelp.ParseObject(File.ReadAllText(NeedFlag(flags, "result-file")));
        var opId = JsonHelp.RequiredString(receipt, "operation_id");
        var status = JsonHelp.RequiredString(receipt, "status");
        var currentStep = state["step"]?.GetValue<int>() ?? 0;
        if (Phase() != "waiting" || opId != state["operation_id"]?.ToString())
            throw new RuntimeFailure("unexpected_result", "No matching pending operation");
        if (status is not ("succeeded" or "failed" or "unknown" or "unavailable" or "prepared"))
            throw new RuntimeFailure("result", "Unknown operation status");

        File.WriteAllText(Path.Combine(dir, $"receipt-{currentStep}.json"), JsonHelp.Write(receipt));
        var operation = (JsonObject)state["operation"]!;
        var reply = operation["capability_id"]!.ToString() == "native-reply";
        if (!reply && status == "prepared")
            throw new RuntimeFailure("result", "Prepared is a reply status");

        var recorded = (JsonArray)(state["effects"] ??= new JsonArray());
        ExternalEffects.RecordReceipt(recorded, operation, receipt, currentStep);

        var staged = (JsonArray)(state["staged_results"] ??= new JsonArray());
        var resultRelPath = prefix + $"result-{currentStep}.json";
        staged.Add((JsonNode)new JsonObject
        {
            ["path"] = resultRelPath,
            ["content"] = JsonHelp.Write(receipt)
        });

        if (reply)
        {
            var resultWrites = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in staged.OfType<JsonObject>())
                resultWrites[JsonHelp.RequiredString(item, "path")] = JsonHelp.RequiredString(item, "content");
            if (!resultWrites.ContainsKey(resultRelPath))
                resultWrites[resultRelPath] = JsonHelp.Write(receipt);
            state["staged_results"] = new JsonArray();
            state["pending_operations"] = new JsonArray();
            state.Remove("last_batch_result_paths");

            var resultBases = new Dictionary<string, string>(StringComparer.Ordinal);
            if (status == "succeeded")
            {
                var reference = JsonHelp.RequiredString(receipt, "delivery_reference");
                if (bot.Outreach)
                {
                    var path = $"bots/{bot.BotId}/history.md";
                    var history = await publisher.TryReadOriginTextAsync(path);
                    resultBases[path] = history is null ? "missing" : Hashing.Sha256(history);
                    var body = JsonHelp.RequiredString(JsonHelp.RequiredObject(operation, "arguments"), "body");
                    resultWrites[path] = (history ?? "") + $"\n## 配信確認\n- operation_id: {opId}\n- delivery_reference: {reference}\n" +
                        $"- confirmed_at_utc: {DateTimeOffset.UtcNow:O}\n- targets: {Targets(body).ToJsonString()}\n" +
                        $"- body_json: {JsonValue.Create(body)!.ToJsonString()}\n";
                }
            }
            return await Prepare(resultWrites, resultBases, null, "finish", $"result-{currentStep}");
        }

        // Non-reply operation completed: dequeue next queued operation without invoking LLM if remaining.
        var pending = state["pending_operations"] as JsonArray ?? new JsonArray();
        while (pending.Count > 0)
        {
            var nextEntry = JsonHelp.CloneObject((JsonObject)pending[0]!);
            pending.RemoveAt(0);
            var nextStep = nextEntry["step"]!.GetValue<int>();
            var nextOpId = JsonHelp.RequiredString(nextEntry, "operation_id");
            var nextOp = JsonHelp.RequiredObject(nextEntry, "operation");
            var duplicate = ExternalEffects.Duplicate(recorded, nextOp);
            if (duplicate != null)
            {
                var dupJson = new JsonObject
                {
                    ["status"] = "not_dispatched",
                    ["reason"] = "duplicate_effect",
                    ["original_status"] = duplicate["status"]!.DeepClone(),
                    ["original_operation_id"] = duplicate["operation_id"]?.DeepClone(),
                    ["original_agent_step"] = duplicate["step"]?.DeepClone()
                }.ToJsonString();
                staged.Add((JsonNode)new JsonObject
                {
                    ["path"] = prefix + $"result-{nextStep}.json",
                    ["content"] = dupJson
                });
                state["duplicate_count"] = JsonNode.DeepEquals(state["duplicate"], duplicate)
                    ? (state["duplicate_count"]?.GetValue<int>() ?? 0) + 1 : 1;
                state["duplicate"] = duplicate.DeepClone();
                continue;
            }

            var nextCap = JsonHelp.RequiredString(nextOp, "capability_id");
            state["step"] = nextStep;
            state["operation_id"] = nextOpId;
            state["operation"] = nextOp.DeepClone();
            state["outcome"] = nextCap == "native-reply" ? "notify" : "operation";
            Save("waiting");
            return new JsonObject
            {
                ["status"] = "execute",
                ["operation_id"] = nextOpId,
                ["operation"] = nextOp.DeepClone()
            };
        }

        // Batch exhausted: publish all staged results in one commit and resume Think() in the same session.
        var batchWrites = new Dictionary<string, string>(StringComparer.Ordinal);
        var batchPaths = new JsonArray();
        foreach (var item in staged.OfType<JsonObject>())
        {
            var itemPath = JsonHelp.RequiredString(item, "path");
            batchWrites[itemPath] = JsonHelp.RequiredString(item, "content");
            batchPaths.Add((JsonNode)JsonValue.Create(itemPath)!);
        }
        if (batchWrites.Count == 0)
        {
            batchWrites[resultRelPath] = JsonHelp.Write(receipt);
            batchPaths.Add((JsonNode)JsonValue.Create(resultRelPath)!);
        }
        state["staged_results"] = new JsonArray();
        state["pending_operations"] = new JsonArray();
        state["last_batch_result_paths"] = batchPaths;
        return await Prepare(batchWrites, new Dictionary<string, string>(StringComparer.Ordinal), null, "think", $"result-{currentStep}");
    }

    private static async Task RecordAcknowledgementAsync(JsonObject evidence, string? replyTo, string bot, string currentEvent,
        string input, string cache, string revision, string sourcePrefix, Dictionary<string, string> writes, Dictionary<string, string> bases)
    {
        var operation = evidence["operation_id"]?.ToString() ?? "";
        var match = Regex.Match(operation, @"\A(event-[a-f0-9]{64})-([1-9][0-9]*)\z");
        if (!match.Success || match.Groups[1].Value == currentEvent) return;
        var original = $"bots/{bot}/events/{match.Groups[1].Value}/";
        var step = match.Groups[2].Value;
        var confirmation = original + $"confirmation-{step}.json";
        async Task<string?> ReadAtDecision(string path)
        {
            var read = await GitProcess.RunAsync(cache, "show", revision + ":" + path);
            return read.Code == 0 ? read.Stdout.Replace("\r\n", "\n") : null;
        }
        if (await ReadAtDecision(confirmation) != null) return;
        var decisionText = await ReadAtDecision(original + $"decision-{step}.json");
        var resultText = await ReadAtDecision(original + $"result-{step}.json");
        if (decisionText == null || resultText == null) return;
        var receipt = JsonHelp.ParseObject(resultText);
        var action = JsonHelp.ParseObject(decisionText)["operation"];
        if (receipt["operation_id"]?.ToString() != operation || receipt["status"]?.ToString() != "prepared"
            || action?["capability_id"]?.ToString() != "native-reply") return;
        var body = action["arguments"]!["body"]!.ToString();
        var quote = evidence["source_quote"]?.ToString();
        var excerpt = evidence["body_quote"]?.ToString();
        if (Hashing.Sha256(body) != evidence["body_sha256"]?.ToString() || string.IsNullOrWhiteSpace(quote)
            || !input.Contains(quote, StringComparison.Ordinal)) return;
        if (replyTo != operation)
        {
            if (replyTo != null) return;
            var targets = Targets(quote).Select(t => t!.ToString()).ToHashSet(StringComparer.Ordinal);
            var quotedBody = !string.IsNullOrWhiteSpace(excerpt) && excerpt == body && quote.Contains(body, StringComparison.Ordinal);
            var indexPath = $"bots/{bot}/outreach-attempts.jsonl";
            var index = await ReadAtDecision(indexPath);
            if (index == null) return;
            var matches = index.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(JsonHelp.ParseObject)
                .Where(a => JsonHelp.RequiredArray(a, "targets").Any(t => targets.Contains(t!.ToString())) ||
                    (quotedBody && a["body_sha256"]?.ToString() == Hashing.Sha256(body)))
                .Select(a => a["operation_id"]?.ToString()).Distinct().Take(2).ToArray();
            if (matches.Length != 1 || matches[0] != operation) return;
            bases[indexPath] = Hashing.Sha256(index);
        }
        var historyPath = $"bots/{bot}/history.md";
        var history = await ReadAtDecision(historyPath);
        var time = DateTimeOffset.UtcNow.ToString("O");
        bases[confirmation] = "missing";
        bases[historyPath] = history == null ? "missing" : Hashing.Sha256(history);
        writes[confirmation] = new JsonObject
        {
            ["operation_id"] = operation,
            ["body_sha256"] = Hashing.Sha256(body),
            ["basis"] = "user_acknowledgement",
            ["source_file"] = sourcePrefix + "input.txt",
            ["source_quote"] = quote,
            ["source_sha256"] = Hashing.Sha256(input.Replace("\r\n", "\n")),
            ["confirmed_at_utc"] = time
        }.ToJsonString();
        writes[historyPath] = (history ?? "") + $"\n## 受領確認\n- operation_id: {operation}\n- confirmation_file: {confirmation}\n" +
            $"- confirmed_at_utc: {time}\n- targets: {Targets(body).ToJsonString()}\n- body_json: {JsonValue.Create(body)!.ToJsonString()}\n";
    }
}

[JsonSerializable(typeof(PublishRequest))]
[JsonSerializable(typeof(List<WorkspaceMemoryMerge>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class OutreachJson : JsonSerializerContext { }
