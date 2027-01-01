using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BotRuntime;

// 接続PC上で都度起動する直接協働ハーネス。Bot向け(bot)とエージェント向け(agent)の2つの呼び口を提供する。
// 常駐監視・HTTPサーバー・Publisherトランザクション・push内容審査は持たない。
static class Collab
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    internal static string ComputeEventId(string botId, string eventKey) =>
        "event-" + Hashing.Sha256(new JsonArray("collab-v1", botId, eventKey).ToJsonString());

    public static async Task<JsonObject> RunBotAsync(
        Dictionary<string, string> flags,
        string subcommand,
        Func<FacadeRunInput, CancellationToken, Task<FacadeRunOutcome>>? facadeRunner = null,
        BotCatalog? catalog = null,
        ExecutionConfig? config = null,
        CancellationToken cancellationToken = default)
    {
        if (subcommand is "help" or "--help" or "-h")
        {
            return new JsonObject
            {
                ["interface"] = "bot",
                ["commands"] = new JsonArray("start", "status", "claim", "result"),
                ["usage"] = BotUsage()
            };
        }

        var dataRoot = Path.GetFullPath(NeedFlag(flags, "data-root"));
        var botId = NeedFlag(flags, "bot");
        var eventKey = NeedFlag(flags, "event");
        var eventId = ComputeEventId(botId, eventKey);
        var eventDir = Path.Combine(dataRoot, "events", eventId);
        var claimsDir = Path.Combine(eventDir, "claims");

        if (subcommand == "status")
            return BuildStatusResponse(eventDir, eventId, botId, eventKey);

        if (subcommand == "claim")
            return ExecuteClaim(claimsDir, eventId, flags);

        catalog ??= BotCatalog.Resolve(flags);
        var bot = catalog.GetBot(botId);
        config ??= ExecutionConfig.Load(NeedFlag(flags, "execution-config"), flags);
        var resolvedTargets = config.ResolveForBot(bot.BotId);
        var runner = facadeRunner ?? FacadeClient.RunAsync;

        Directory.CreateDirectory(eventDir);
        Directory.CreateDirectory(claimsDir);
        Directory.CreateDirectory(Path.Combine(eventDir, "scratch"));
        Directory.CreateDirectory(Path.Combine(eventDir, "results"));

        using var driverLock = new ExclusiveLock(Path.Combine(eventDir, "driver.lock"));
        var state = LoadStateUnderLock(eventDir);

        if (subcommand == "start")
        {
            var trigger = NeedFlag(flags, "trigger");
            if (trigger is not ("chat" or "routine"))
                throw new RuntimeFailure("usage", "Expected --trigger chat or routine.");
            var text = await File.ReadAllTextAsync(NeedFlag(flags, "text-file"), Utf8NoBom, cancellationToken);
            var replyTo = flags.GetValueOrDefault("reply-to");
            if (string.IsNullOrWhiteSpace(replyTo)) replyTo = null;

            var phase = GetPhase(state);
            if (phase != "new")
            {
                var inputPath = Path.Combine(eventDir, "input.txt");
                var existingInput = File.Exists(inputPath) ? await File.ReadAllTextAsync(inputPath, Utf8NoBom, cancellationToken) : "";
                if (!string.Equals(JsonHelp.OptionalString(state, "trigger"), trigger, StringComparison.Ordinal)
                    || !string.Equals(JsonHelp.OptionalString(state, "reply_to"), replyTo, StringComparison.Ordinal)
                    || !string.Equals(existingInput, text, StringComparison.Ordinal))
                    throw new RuntimeFailure("event_conflict", "Event already exists with a different trigger, reply_to, or input text.");

                if (phase == "preparing")
                {
                    var retryWorkspace = await PrepareWorkspaceAsync(dataRoot, eventDir, config, cancellationToken);
                    state["workspace_path"] = retryWorkspace;
                    state["has_git_workspace"] = !string.IsNullOrWhiteSpace(config.RepositoryPath);
                    SaveStateUnderLock(eventDir, state);
                    return await RunTurnAsync(eventDir, dataRoot, eventId, bot, catalog, config, resolvedTargets, runner, state, cancellationToken);
                }
                if (phase == "turn_committed")
                    return await ApplyTurnSubmissionAsync(eventDir, dataRoot, eventId, bot, catalog, config, runner, state, cancellationToken);
                if (phase == "waiting")
                    return BuildWaitingOrExecute(eventDir, eventId, state);
                if (phase == "judging")
                    return StopEvent(eventDir, eventId, state, "judgment", "interrupted_judgment", isUsageLimit: false, "not_applicable", "Agent turn was interrupted without committing.");
                return BuildTerminalOrCurrentResponse(eventDir, eventId, state);
            }

            // 初回受付の初期化
            await File.WriteAllTextAsync(Path.Combine(eventDir, "input.txt"), text, Utf8NoBom, cancellationToken);
            state["event_id"] = eventId;
            state["bot_id"] = bot.BotId;
            state["event_key"] = eventKey;
            state["trigger"] = trigger;
            if (replyTo is not null) state["reply_to"] = replyTo;
            state["step"] = 0;
            state["turn"] = 0;
            state["effects"] = new JsonArray();
            state["pending_operations"] = new JsonArray();
            state["recorded_results"] = new JsonObject();
            state["record_sync_status"] = "not_applicable";
            state["configured_execution"] = resolvedTargets.ToJson();
            state["selected_role"] = "primary";
            state["selected_target"] = resolvedTargets.Primary.ToJson();
            state["attempts"] = new JsonArray();
            state["fallback"] = new JsonObject { ["switched"] = false, ["reason"] = null };
            state["catalog_path"] = ResolveCatalogPath(flags);
            state["created_at_utc"] = DateTimeOffset.UtcNow.ToString("O");
            state["phase"] = "preparing";
            SaveStateUnderLock(eventDir, state);

            var workspace = await PrepareWorkspaceAsync(dataRoot, eventDir, config, cancellationToken);
            state["workspace_path"] = workspace;
            state["has_git_workspace"] = !string.IsNullOrWhiteSpace(config.RepositoryPath);
            SaveStateUnderLock(eventDir, state);

            return await RunTurnAsync(eventDir, dataRoot, eventId, bot, catalog, config, resolvedTargets, runner, state, cancellationToken);
        }

        if (subcommand == "result")
        {
            var resultPath = NeedFlag(flags, "result-file");
            var rawResult = await File.ReadAllTextAsync(resultPath, Utf8NoBom, cancellationToken);
            var rawHash = Hashing.Sha256(rawResult);
            var receipt = JsonHelp.ParseObject(rawResult);
            var opId = JsonHelp.RequiredString(receipt, "operation_id");
            var status = JsonHelp.RequiredString(receipt, "status");
            if (status is not ("succeeded" or "failed" or "unknown" or "unavailable" or "prepared"))
                throw new RuntimeFailure("result", "Unknown operation status: " + status);

            var recordedResults = EnsureObject(state, "recorded_results");
            var isPreparedFollowUp = false;
            if (recordedResults.TryGetPropertyValue(opId, out var prevHashNode) && prevHashNode is JsonValue prevVal)
            {
                var prevHash = prevVal.GetValue<string>();
                if (string.Equals(prevHash, rawHash, StringComparison.Ordinal))
                    return BuildTerminalOrCurrentResponse(eventDir, eventId, state);

                // prepared から実送達確定（succeeded）または配信失敗/不明への明示的遷移のみ許可する。
                var priorOp = state["operation"] as JsonObject;
                var priorCapId = priorOp is null ? null : JsonHelp.OptionalString(priorOp, "capability_id");
                var priorIsReply = !string.IsNullOrWhiteSpace(priorCapId) && catalog.IsReplyCapability(priorCapId);
                if (priorIsReply
                    && string.Equals(JsonHelp.OptionalString(state, "operation_id"), opId, StringComparison.Ordinal)
                    && string.Equals(JsonHelp.OptionalString(state, "delivery_status"), "prepared", StringComparison.Ordinal)
                    && status is "succeeded" or "failed" or "unknown" or "unavailable")
                {
                    isPreparedFollowUp = true;
                }
                else
                {
                    throw new RuntimeFailure("result_conflict", $"Conflicting result resubmitted for operation_id '{opId}'.");
                }
            }

            if (!isPreparedFollowUp && (GetPhase(state) != "waiting" || !string.Equals(JsonHelp.OptionalString(state, "operation_id"), opId, StringComparison.Ordinal)))
                throw new RuntimeFailure("unexpected_result", $"No matching pending operation for operation_id '{opId}'.");

            var currentStep = state["step"]?.GetValue<int>() ?? 0;
            var operation = state["operation"] as JsonObject
                ?? throw new RuntimeFailure("invalid_state", "Waiting event has no operation payload.");
            var capId = JsonHelp.RequiredString(operation, "capability_id");
            var isReply = catalog.IsReplyCapability(capId);

            if (!isReply && status == "prepared")
                throw new RuntimeFailure("result", "Status 'prepared' is only valid for reply capabilities.");

            var deliveryRef = JsonHelp.OptionalString(receipt, "delivery_reference");
            if (isReply && status == "succeeded" && string.IsNullOrWhiteSpace(deliveryRef))
                throw new RuntimeFailure("result", "Reply status 'succeeded' requires a non-empty delivery_reference.");

            var resultFileName = isPreparedFollowUp ? $"result-{currentStep}-delivery.json" : $"result-{currentStep}.json";
            await File.WriteAllTextAsync(Path.Combine(eventDir, "results", resultFileName), JsonHelp.Write(receipt), Utf8NoBom, cancellationToken);
            if (isPreparedFollowUp)
            {
                var history = EnsureArray(state, "recorded_result_history");
                history.Add((JsonNode)new JsonObject
                {
                    ["operation_id"] = opId,
                    ["previous_hash"] = recordedResults[opId]?.DeepClone(),
                    ["next_hash"] = rawHash,
                    ["previous_delivery_status"] = "prepared",
                    ["next_status"] = status
                });
            }
            recordedResults[opId] = rawHash;

            var effects = EnsureArray(state, "effects");
            ExternalEffects.RecordReceipt(effects, operation, receipt, currentStep, catalog);

            var batchResultFiles = EnsureArray(state, "last_batch_result_files");
            batchResultFiles.Add((JsonNode)JsonValue.Create(Path.Combine(eventDir, "results", resultFileName))!);

            if (isReply)
            {
                state["pending_operations"] = new JsonArray();
                if (status == "succeeded")
                {
                    state["delivery_status"] = "confirmed";
                    state["delivery_reference"] = deliveryRef;
                    AppendDeliveryLedger(dataRoot, bot.BotId, eventId, opId, operation, "confirmed", deliveryRef);
                    if (string.Equals(JsonHelp.OptionalString(state, "record_sync_status"), "failed", StringComparison.Ordinal))
                    {
                        AppendPendingRecord(dataRoot, bot.BotId, eventId, state);
                        return StopEvent(eventDir, eventId, state, "record_sync", "record_sync_failed", isUsageLimit: false,
                            "not_applicable", JsonHelp.OptionalString(state, "record_sync_note") ?? "Record sync failed before completion.",
                            outcome: "notify");
                    }
                    state["outcome"] = "notify";
                    state["phase"] = "finished";
                    SaveStateUnderLock(eventDir, state);
                    return BuildTerminalOrCurrentResponse(eventDir, eventId, state);
                }

                if (status == "prepared")
                {
                    state["delivery_status"] = "prepared";
                    AppendDeliveryLedger(dataRoot, bot.BotId, eventId, opId, operation, "prepared", null);
                    if (string.Equals(JsonHelp.OptionalString(state, "record_sync_status"), "failed", StringComparison.Ordinal))
                    {
                        AppendPendingRecord(dataRoot, bot.BotId, eventId, state);
                        return StopEvent(eventDir, eventId, state, "record_sync", "record_sync_failed", isUsageLimit: false,
                            "not_applicable", JsonHelp.OptionalString(state, "record_sync_note") ?? "Record sync failed before completion.",
                            outcome: "notify");
                    }
                    state["outcome"] = "notify";
                    state["phase"] = "finished";
                    SaveStateUnderLock(eventDir, state);
                    return BuildTerminalOrCurrentResponse(eventDir, eventId, state);
                }

                // failed / unavailable / unknown は通知済み台帳へ書かず、再送も再推論もせず停止報告する。
                state["delivery_status"] = status;
                state["outcome"] = "notify";
                if (string.Equals(JsonHelp.OptionalString(state, "record_sync_status"), "failed", StringComparison.Ordinal))
                    AppendPendingRecord(dataRoot, bot.BotId, eventId, state);
                return StopEvent(eventDir, eventId, state, "delivery", "delivery_" + status, isUsageLimit: false,
                    "not_applicable", $"Reply delivery ended with status '{status}'. Do not resend automatically.",
                    outcome: "notify");
            }

            // 非 Reply 操作の完了: キューに残りがあれば LLM を起動せず次の execute を払い出す。
            var pending = EnsureArray(state, "pending_operations");
            while (pending.Count > 0)
            {
                var nextEntry = JsonHelp.CloneObject((JsonObject)pending[0]!);
                pending.RemoveAt(0);
                var nextStep = nextEntry["step"]!.GetValue<int>();
                var nextOpId = JsonHelp.RequiredString(nextEntry, "operation_id");
                var nextOp = JsonHelp.RequiredObject(nextEntry, "operation");
                var duplicate = ExternalEffects.Duplicate(effects, nextOp, catalog);
                if (duplicate is not null)
                {
                    var dupFile = Path.Combine(eventDir, "results", $"result-{nextStep}.json");
                    var dupPayload = new JsonObject
                    {
                        ["operation_id"] = nextOpId,
                        ["status"] = "not_dispatched",
                        ["reason"] = "duplicate_effect",
                        ["original_status"] = duplicate["status"]?.DeepClone()
                    };
                    await File.WriteAllTextAsync(dupFile, JsonHelp.Write(dupPayload), Utf8NoBom, cancellationToken);
                    batchResultFiles.Add((JsonNode)JsonValue.Create(dupFile)!);
                    continue;
                }

                state["step"] = nextStep;
                state["operation_id"] = nextOpId;
                state["operation"] = nextOp.DeepClone();
                state["phase"] = "waiting";
                SaveStateUnderLock(eventDir, state);
                return BuildExecuteResponse(eventId, state);
            }

            // バッチ内の全操作が消化されたため、同一ターゲット・同一セッション・同一ワークスペースで継続ターンを起動する。
            return await RunTurnAsync(eventDir, dataRoot, eventId, bot, catalog, config, resolvedTargets, runner, state, cancellationToken);
        }

        throw new RuntimeFailure("usage", "Unknown bot command: " + subcommand + Environment.NewLine + BotUsage());
    }

    public static async Task<JsonObject> RunAgentAsync(
        Dictionary<string, string> flags,
        string subcommand,
        BotCatalog? catalog = null)
    {
        if (subcommand is "help" or "--help" or "-h")
        {
            return new JsonObject
            {
                ["interface"] = "agent",
                ["commands"] = new JsonArray("record-effect", "request-operations", "complete"),
                ["usage"] = AgentUsage()
            };
        }

        var dataRoot = Path.GetFullPath(NeedFlag(flags, "data-root"));
        var eventId = NeedEventIdFlag(flags);
        var turnToken = NeedFlag(flags, "turn-token");
        var eventDir = Path.Combine(dataRoot, "events", eventId);
        var scratchDir = Path.Combine(eventDir, "scratch");

        if (subcommand == "record-effect")
        {
            var kind = NeedFlag(flags, "kind");
            var status = NeedFlag(flags, "status");
            var evidence = ReadTextFlagOrFile(scratchDir, flags, "evidence", "evidence-file");
            var args = ReadOptionalJsonFlagOrFile(scratchDir, flags, "arguments-json", "arguments-file")
                ?? (flags.TryGetValue("arguments", out var altArgs) && !string.IsNullOrWhiteSpace(altArgs)
                    ? JsonHelp.ParseObject(altArgs)
                    : new JsonObject());

            return WithStateLock(eventDir, state =>
            {
                RequireActiveTurn(eventDir, eventId, state, turnToken);
                var resolvedCatalog = catalog ?? ResolveCatalogFromStateOrFlags(flags, state);
                var turn = state["turn"]?.GetValue<int>() ?? 1;
                var effects = EnsureArray(state, "effects");
                ExternalEffects.RecordAgentEffect(effects, turn, kind, args, status, evidence, resolvedCatalog);
                SaveState(eventDir, state);
                return new JsonObject
                {
                    ["ok"] = true,
                    ["kind"] = kind,
                    ["status"] = status,
                    ["effects_count"] = effects.Count
                };
            });
        }

        if (subcommand == "request-operations")
        {
            var reason = ReadTextFlagOrFile(scratchDir, flags, "reason", "reason-file").Trim();
            if (string.IsNullOrWhiteSpace(reason))
                throw new RuntimeFailure("decision", "Reason must not be empty.");
            var opsPath = ResolveAgentFile(scratchDir, NeedFlag(flags, "operations-file"));
            var parsedNode = JsonNode.Parse(await File.ReadAllTextAsync(opsPath, Utf8NoBom))
                ?? throw new RuntimeFailure("decision", "Expected a JSON array of operations.");
            var operations = parsedNode as JsonArray
                ?? throw new RuntimeFailure("decision", "Expected a JSON array in --operations-file.");
            if (operations.Count == 0)
                throw new RuntimeFailure("decision", "Expected at least one operation; use 'agent complete' when no operations are needed.");
            var recordStatus = ParseRecordStatus(flags.GetValueOrDefault("record-status"));
            var recordNote = flags.GetValueOrDefault("record-note");

            return WithStateLock(eventDir, state =>
            {
                RequireActiveTurn(eventDir, eventId, state, turnToken);
                var resolvedCatalog = catalog ?? ResolveCatalogFromStateOrFlags(flags, state);
                var bot = resolvedCatalog.GetBot(JsonHelp.RequiredString(state, "bot_id"));
                var trigger = JsonHelp.OptionalString(state, "trigger");
                var allowed = bot.AllowedCapabilities(resolvedCatalog, trigger);
                var effects = state["effects"] as JsonArray ?? new JsonArray();
                var batchWriteKeys = new HashSet<string>(StringComparer.Ordinal);

                for (var i = 0; i < operations.Count; i++)
                {
                    var opObj = operations[i] as JsonObject
                        ?? throw new RuntimeFailure("decision", $"Operation at index {i} must be a JSON object.");
                    var capId = JsonHelp.RequiredString(opObj, "capability_id");
                    var opArgs = JsonHelp.RequiredObject(opObj, "arguments");
                    if (!allowed.Contains(capId, StringComparer.Ordinal))
                        throw new RuntimeFailure("capability", $"Capability '{capId}' is not permitted for bot '{bot.BotId}' (trigger='{trigger}').");
                    var capDef = resolvedCatalog.GetDeclaredCapability(capId);
                    if (capDef.Effect == CapabilityEffect.Reply && operations.Count != 1)
                        throw new RuntimeFailure("decision", $"Reply capability '{capId}' cannot be batched with other operations.");
                    BotCatalog.ValidateArguments(capDef, opArgs);

                    var dup = ExternalEffects.Duplicate(effects, opObj, resolvedCatalog);
                    if (dup is not null)
                    {
                        var prevStatus = dup["status"]?.ToString() ?? "unknown";
                        throw new RuntimeFailure("duplicate_effect", $"Operation {i} ('{capId}') duplicates an already recorded external effect (status='{prevStatus}').");
                    }
                    if (ExternalEffects.IsTrackedEffect(capId, resolvedCatalog))
                    {
                        var dedupToken = capId + "\0" + ExternalEffects.Key(capId, opArgs, resolvedCatalog);
                        if (!batchWriteKeys.Add(dedupToken))
                            throw new RuntimeFailure("duplicate_effect", $"Duplicate write operation '{capId}' within the same batch.");
                    }
                }

                state["turn_submission"] = new JsonObject
                {
                    ["kind"] = "operations",
                    ["turn"] = state["turn"]!.DeepClone(),
                    ["reason"] = reason,
                    ["operations"] = operations.DeepClone(),
                    ["record_status"] = recordStatus,
                    ["record_note"] = string.IsNullOrWhiteSpace(recordNote) ? null : JsonValue.Create(recordNote)
                };
                state["turn_committed"] = true;
                state["turn_committed_at_utc"] = DateTimeOffset.UtcNow.ToString("O");
                state["phase"] = "turn_committed";
                SaveState(eventDir, state);
                return new JsonObject
                {
                    ["committed"] = true,
                    ["kind"] = "operations",
                    ["operation_count"] = operations.Count,
                    ["record_status"] = recordStatus
                };
            });
        }

        if (subcommand == "complete")
        {
            var outcome = NeedFlag(flags, "outcome");
            if (outcome is not ("quiet" or "uncertain" or "updated"))
                throw new RuntimeFailure("decision", "Outcome for 'agent complete' must be quiet, uncertain, or updated.");
            var reason = ReadTextFlagOrFile(scratchDir, flags, "reason", "reason-file").Trim();
            if (string.IsNullOrWhiteSpace(reason))
                throw new RuntimeFailure("decision", "Reason must not be empty.");
            var recordStatus = ParseRecordStatus(flags.GetValueOrDefault("record-status"));
            var recordNote = flags.GetValueOrDefault("record-note");

            return WithStateLock(eventDir, state =>
            {
                RequireActiveTurn(eventDir, eventId, state, turnToken);
                state["turn_submission"] = new JsonObject
                {
                    ["kind"] = "complete",
                    ["turn"] = state["turn"]!.DeepClone(),
                    ["outcome"] = outcome,
                    ["reason"] = reason,
                    ["record_status"] = recordStatus,
                    ["record_note"] = string.IsNullOrWhiteSpace(recordNote) ? null : JsonValue.Create(recordNote)
                };
                state["turn_committed"] = true;
                state["turn_committed_at_utc"] = DateTimeOffset.UtcNow.ToString("O");
                state["phase"] = "turn_committed";
                SaveState(eventDir, state);
                return new JsonObject
                {
                    ["committed"] = true,
                    ["kind"] = "complete",
                    ["outcome"] = outcome,
                    ["record_status"] = recordStatus
                };
            });
        }

        throw new RuntimeFailure("usage", "Unknown agent command: " + subcommand + Environment.NewLine + AgentUsage());
    }

    private static async Task<JsonObject> RunTurnAsync(
        string eventDir,
        string dataRoot,
        string eventId,
        BotDefinition bot,
        BotCatalog catalog,
        ExecutionConfig config,
        ResolvedExecutionTargets resolvedTargets,
        Func<FacadeRunInput, CancellationToken, Task<FacadeRunOutcome>> runner,
        JsonObject state,
        CancellationToken cancellationToken)
    {
        var turn = (state["turn"]?.GetValue<int>() ?? 0) + 1;
        state["turn"] = turn;
        var workspace = JsonHelp.RequiredString(state, "workspace_path");
        var hasGit = state["has_git_workspace"]?.GetValue<bool>() == true;
        var role = JsonHelp.OptionalString(state, "selected_role") ?? "primary";
        var target = role == "secondary" && resolvedTargets.Secondary is not null
            ? resolvedTargets.Secondary
            : resolvedTargets.Primary;
        state["selected_target"] = target.ToJson();
        var sessionId = JsonHelp.OptionalString(state, "session_id");

        while (true)
        {
            var baseline = await CaptureWorkspaceBaselineAsync(workspace, hasGit);
            var turnToken = Guid.NewGuid().ToString("N");
            state["turn_token"] = turnToken;
            state["turn_committed"] = false;
            state["phase"] = "judging";
            SaveStateUnderLock(eventDir, state);

            var prompt = BuildPrompt(eventDir, dataRoot, eventId, bot, catalog, config, workspace, hasGit, turn, turnToken, state);
            var roundDir = Path.Combine(eventDir, "agent", $"turn-{turn}-{role}");
            Directory.CreateDirectory(roundDir);
            await File.WriteAllTextAsync(Path.Combine(roundDir, "prompt.md"), prompt, Utf8NoBom, cancellationToken);

            var runInput = new FacadeRunInput(
                config.FacadeCli,
                target,
                prompt,
                workspace,
                sessionId,
                AutoApprove: true,
                config.TimeoutSeconds);
            var outcome = await runner(runInput, cancellationToken);

            // 試行履歴を記録（生ログ本文は保持せずメタ情報と短文サマリのみ）
            var attemptObj = new JsonObject
            {
                ["turn"] = turn,
                ["role"] = role,
                ["agent"] = target.Agent,
                ["status"] = outcome.Status,
                ["process_exit_code"] = outcome.ProcessExitCode,
                ["failure_kind"] = outcome.Failure?.Kind is null ? null : JsonValue.Create(outcome.Failure.Kind),
                ["work_state"] = outcome.Failure?.WorkState is null ? null : JsonValue.Create(outcome.Failure.WorkState),
                ["session_id"] = (outcome.SessionId ?? outcome.Recovery?.SessionId) is string sid ? JsonValue.Create(sid) : null,
                ["at_utc"] = DateTimeOffset.UtcNow.ToString("O")
            };
            if (!string.IsNullOrWhiteSpace(target.Model)) attemptObj["model"] = target.Model;
            if (!string.IsNullOrWhiteSpace(target.ReasoningEffort)) attemptObj["reasoning_effort"] = target.ReasoningEffort;
            if (target.Fast.HasValue) attemptObj["fast"] = target.Fast.Value;

            var committed = WithStateLock(eventDir, latest =>
            {
                state = latest;
                EnsureArray(state, "attempts").Add((JsonNode)attemptObj);
                var observedSession = outcome.SessionId ?? outcome.Recovery?.SessionId;
                if (!string.IsNullOrWhiteSpace(observedSession))
                    state["session_id"] = observedSession;
                var isCommitted = state["turn_committed"]?.GetValue<bool>() == true;
                state.Remove("turn_token");
                state["turn_committed"] = false;
                SaveState(eventDir, state);
                return isCommitted;
            });

            // 最優先: 確定済み判断があれば CLI 異常終了やタイムアウトでも確定結果を採用する。
            if (committed)
                return await ApplyTurnSubmissionAsync(eventDir, dataRoot, eventId, bot, catalog, config, runner, state, cancellationToken);

            if (outcome.Status == "completed")
            {
                return StopEvent(eventDir, eventId, state, "judgment", "decision_missing", isUsageLimit: false,
                    "not_applicable", "Agent exited cleanly without committing via agent request-operations or agent complete.");
            }

            var isUsageLimit = string.Equals(outcome.Failure?.Kind, "usage_limit", StringComparison.Ordinal);
            var effectsCount = (state["effects"] as JsonArray)?.Count ?? 0;
            var afterBaseline = await CaptureWorkspaceBaselineAsync(workspace, hasGit);
            var workspaceUnchanged = string.Equals(baseline, afterBaseline, StringComparison.Ordinal);

            var fallbackDecision = EvaluateFallbackDecision(
                turn,
                role,
                resolvedTargets.Secondary is not null,
                committed,
                effectsCount,
                workspaceUnchanged,
                outcome);

            if (fallbackDecision == "switched")
            {
                // セカンダリへ1回だけ切り替え、以降の継続ターンでも固定する。
                role = "secondary";
                target = resolvedTargets.Secondary!;
                sessionId = null;
                state["selected_role"] = role;
                state["selected_target"] = target.ToJson();
                state.Remove("session_id");
                state["fallback"] = new JsonObject
                {
                    ["switched"] = true,
                    ["reason"] = "primary_pre_work_usage_limit",
                    ["from"] = resolvedTargets.Primary.ToJson(),
                    ["to"] = target.ToJson()
                };
                SaveStateUnderLock(eventDir, state);
                continue;
            }

            var reasonCode = isUsageLimit
                ? "usage_limit"
                : outcome.Failure?.Kind ?? (outcome.Status == "timed_out" ? "timeout" : outcome.Status == "cancelled" ? "cancelled" : "agent_failed");
            var cause = outcome.Failure?.Summary ?? outcome.Error ?? $"Agent stopped with status '{outcome.Status}'.";
            return StopEvent(eventDir, eventId, state, "judgment", reasonCode, isUsageLimit, fallbackDecision, cause);
        }
    }

    internal static string EvaluateFallbackDecision(
        int turn,
        string role,
        bool hasSecondary,
        bool turnCommitted,
        int effectsCount,
        bool workspaceUnchanged,
        FacadeRunOutcome outcome)
    {
        if (role != "primary") return "secondary_already_selected";
        if (!hasSecondary) return "no_secondary_configured";
        if (turn != 1) return "not_first_turn";
        if (turnCommitted) return "turn_already_committed";
        if (effectsCount > 0) return "external_effects_recorded";
        if (!workspaceUnchanged) return "workspace_modified";
        if (!string.Equals(outcome.Status, "failed", StringComparison.Ordinal)) return "not_usage_limit_failure";
        if (!string.Equals(outcome.Failure?.Kind, "usage_limit", StringComparison.Ordinal)) return "not_usage_limit_failure";
        if (!string.Equals(outcome.Failure?.WorkState, "not_started", StringComparison.Ordinal)) return "work_state_not_confirmed_unstarted";
        return "switched";
    }

    private static async Task<JsonObject> ApplyTurnSubmissionAsync(
        string eventDir,
        string dataRoot,
        string eventId,
        BotDefinition bot,
        BotCatalog catalog,
        ExecutionConfig config,
        Func<FacadeRunInput, CancellationToken, Task<FacadeRunOutcome>> runner,
        JsonObject state,
        CancellationToken cancellationToken)
    {
        var submission = state["turn_submission"] as JsonObject
            ?? throw new RuntimeFailure("invalid_state", "Turn committed without submission payload.");
        var kind = JsonHelp.RequiredString(submission, "kind");
        var reason = JsonHelp.RequiredString(submission, "reason");
        var recordStatus = JsonHelp.OptionalString(submission, "record_status") ?? "not_applicable";
        var recordNote = JsonHelp.OptionalString(submission, "record_note");
        state["record_sync_status"] = recordStatus;
        if (!string.IsNullOrWhiteSpace(recordNote)) state["record_sync_note"] = recordNote;
        else state.Remove("record_sync_note");
        state["last_reason"] = reason;
        state.Remove("last_batch_result_files");

        if (kind == "complete")
        {
            var outcome = JsonHelp.RequiredString(submission, "outcome");
            state["outcome"] = outcome;
            state["operation_id"] = null;
            state["operation"] = null;
            state["pending_operations"] = new JsonArray();
            state.Remove("turn_submission");

            if (recordStatus == "failed")
            {
                AppendPendingRecord(dataRoot, bot.BotId, eventId, state);
                return StopEvent(eventDir, eventId, state, "record_sync", "record_sync_failed", isUsageLimit: false,
                    "not_applicable", recordNote ?? "Record sync failed after turn completion.", outcome: outcome);
            }

            state["phase"] = "finished";
            SaveStateUnderLock(eventDir, state);
            return BuildTerminalOrCurrentResponse(eventDir, eventId, state);
        }

        // kind == "operations"
        var ops = JsonHelp.RequiredArray(submission, "operations");
        var currentStep = state["step"]?.GetValue<int>() ?? 0;
        var assigned = new List<(int Step, string OpId, JsonObject Op)>(ops.Count);
        for (var i = 0; i < ops.Count; i++)
        {
            var opStep = currentStep + 1 + i;
            var opId = $"{eventId}-{opStep}";
            assigned.Add((opStep, opId, JsonHelp.CloneObject((JsonObject)ops[i]!)));
        }

        var first = assigned[0];
        state["step"] = first.Step;
        state["operation_id"] = first.OpId;
        state["operation"] = first.Op.DeepClone();
        state["pending_operations"] = new JsonArray(assigned.Skip(1).Select(item => (JsonNode)new JsonObject
        {
            ["step"] = item.Step,
            ["operation_id"] = item.OpId,
            ["operation"] = item.Op.DeepClone()
        }).ToArray());
        state.Remove("turn_submission");
        state["phase"] = "waiting";
        SaveStateUnderLock(eventDir, state);
        return BuildExecuteResponse(eventId, state);
    }

    private static string BuildPrompt(
        string eventDir,
        string dataRoot,
        string eventId,
        BotDefinition bot,
        BotCatalog catalog,
        ExecutionConfig config,
        string workspace,
        bool hasGit,
        int turn,
        string turnToken,
        JsonObject state)
    {
        var cli = AgentAdapter.BuildRuntimeCommand();
        var scratchDir = Path.Combine(eventDir, "scratch");
        var trigger = JsonHelp.OptionalString(state, "trigger") ?? "chat";
        var replyTo = JsonHelp.OptionalString(state, "reply_to") ?? "(none)";
        var allowed = bot.AllowedCapabilities(catalog, trigger);
        var capGuides = string.Join("\n", allowed.Select(id => $"- {id}: {catalog.DescribeCapability(bot, id)}"));
        var resources = catalog.Readable(bot).Select(r =>
        {
            var mode = r.Writers.Contains(bot.BotId, StringComparer.Ordinal) ? "更新可" : "読取専用";
            return $"- {r.ResourceId} ({mode}): {Path.Combine(workspace, r.RelativePath.Replace('/', Path.DirectorySeparatorChar))}";
        });
        var effects = (state["effects"] as JsonArray)?.ToJsonString() ?? "[]";
        var safeBotId = SanitizeToken(bot.BotId);
        var deliveriesPath = Path.Combine(dataRoot, "deliveries", safeBotId + ".jsonl");
        var pendingRecordsPath = Path.Combine(dataRoot, "pending-records", safeBotId + ".jsonl");
        var deliveryNote = File.Exists(deliveriesPath)
            ? $"送達台帳（確認済み confirmed のうち history.md 未記載分があれば今回の更新に反映。prepared は通知済みではないため未確認として扱う）: {deliveriesPath}\n"
            : "";
        var pendingNote = File.Exists(pendingRecordsPath)
            ? $"前回の未反映記録台帳（存在する場合、記録未反映分の引き継ぎ確認のみ行い、既成功・成否不明の外部操作や配信は繰り返さないこと）: {pendingRecordsPath}\n"
            : "";
        var gitGuidance = hasGit
            ? $"記録・記憶の反映（Git）: 作業領域 {workspace}（対象ブランチ {config.Branch}）であなた自身が最新化（git fetch origin {config.Branch}）、通常の Git での競合解決、許可された記憶・履歴・活動記録の commit・push と反映確認を行ってください。成功なら --record-status synced、失敗なら --record-status failed --record-note \"<理由>\" を付けて確定してください。記録反映に失敗しても、実行済み・成否不明の外部操作は繰り返さないでください。"
            : "記録・記憶の反映: この設定では Git リポジトリは未指定です。変更不要または別管理なら --record-status not_applicable を付けて確定してください。";

        if (turn == 1)
        {
            var rolePath = Path.Combine(workspace, "bots", bot.BotId, "role.md");
            var inputText = File.Exists(Path.Combine(eventDir, "input.txt"))
                ? File.ReadAllText(Path.Combine(eventDir, "input.txt"), Utf8NoBom)
                : "";
            var refPaths = catalog.ReferencePaths(bot, workspace)
                .Select(p => "- " + Path.Combine(workspace, p.Replace('/', Path.DirectorySeparatorChar)))
                .ToArray();
            var refBlock = refPaths.Length > 0 ? "参考資料:\n" + string.Join("\n", refPaths) + "\n" : "";

            return $"""
                あなたは {bot.BotId} の調査・判断担当です。作業領域: {workspace}
                役割定義: {rolePath}
                {AgentAdapter.TaskBoundary}

                記憶資源:
                {string.Join("\n", resources)}
                {refBlock}{deliveryNote}{pendingNote}{gitGuidance}

                一時ファイル用ディレクトリ: {scratchDir}
                トリガー: {trigger}
                返信先 operation_id (reply_to): {replyTo}
                今回の入力原文:
                {inputText}

                記録済み外部効果: {effects}
                起動元に代行を依頼できる能力（{string.Join(", ", allowed)}）:
                {capGuides}

                ■ ターン終了プロトコル（必須）
                直接外部書込みを実行する場合は、実行前に記録済み外部効果と保存先を確認し、既成功（succeeded）・成否不明（unknown）の効果を繰り返さず、実行後に次を記録してください:
                {cli} agent record-effect --data-root "{dataRoot}" --event-id "{eventId}" --turn-token "{turnToken}" --kind "<kind>" --arguments-file "{Path.Combine(scratchDir, "effect-args.json")}" --status "<succeeded|unknown|failed|unavailable>" --evidence "<確認根拠>"

                必ず次のいずれかでターンを確定してから終了してください（テキスト応答だけでは確定しません）:
                1. 代行操作を依頼する場合（返信能力は他操作と同時にまとめず、先行操作の結果確認後に単独1件で依頼）:
                   {Path.Combine(scratchDir, $"ops-turn-{turn}.json")} に JSON配列 {"""[{"capability_id":"...","arguments":{...}}]"""} を書き出し、次を実行:
                   {cli} agent request-operations --data-root "{dataRoot}" --event-id "{eventId}" --turn-token "{turnToken}" --reason "<判断理由>" --operations-file "{Path.Combine(scratchDir, $"ops-turn-{turn}.json")}" --record-status "<synced|failed|not_applicable>"
                2. 代行せず完了する場合（outcome: quiet / uncertain / updated）:
                   {cli} agent complete --data-root "{dataRoot}" --event-id "{eventId}" --turn-token "{turnToken}" --outcome "<quiet|uncertain|updated>" --reason "<判断理由>" --record-status "<synced|failed|not_applicable>"
                """;
        }

        var resultPaths = (state["last_batch_result_files"] as JsonArray ?? new JsonArray())
            .Select(node => "- " + node!.GetValue<string>())
            .ToArray();
        var syncWarning = string.Equals(JsonHelp.OptionalString(state, "record_sync_status"), "failed", StringComparison.Ordinal)
            ? $"注意: 前ターンの記録反映は failed でした（{JsonHelp.OptionalString(state, "record_sync_note") ?? "詳細なし"}）。解消できたら --record-status synced、未解消なら failed を申告してください。\n"
            : "";

        return $"""
            [継続ターン {turn}] 依頼した操作の実結果が確定しました。作業領域: {workspace}
            今回の turn_token: {turnToken}

            確定した結果ファイル:
            {string.Join("\n", resultPaths)}

            最新の記録済み外部効果: {effects}
            {syncWarning}{deliveryNote}{pendingNote}{gitGuidance}

            結果を確認のうえ、必ず次のいずれかでターンを確定してください:
            - 追加の代行または単独の返信依頼:
              {cli} agent request-operations --data-root "{dataRoot}" --event-id "{eventId}" --turn-token "{turnToken}" --reason "<判断理由>" --operations-file "{Path.Combine(scratchDir, $"ops-turn-{turn}.json")}" --record-status "<synced|failed|not_applicable>"
            - 完了（outcome: quiet / uncertain / updated）:
              {cli} agent complete --data-root "{dataRoot}" --event-id "{eventId}" --turn-token "{turnToken}" --outcome "<quiet|uncertain|updated>" --reason "<判断理由>" --record-status "<synced|failed|not_applicable>"
            """;
    }

    private static async Task<string> PrepareWorkspaceAsync(
        string dataRoot,
        string eventDir,
        ExecutionConfig config,
        CancellationToken cancellationToken)
    {
        var workspace = Path.Combine(eventDir, "workspace");
        if (string.IsNullOrWhiteSpace(config.RepositoryPath))
        {
            Directory.CreateDirectory(workspace);
            return workspace;
        }

        var repoPath = Path.GetFullPath(config.RepositoryPath);
        if (!Directory.Exists(Path.Combine(repoPath, ".git")) && !File.Exists(Path.Combine(repoPath, ".git")))
            throw new RuntimeFailure("config_invalid", "repository_path is not a git repository: " + repoPath);

        if (File.Exists(Path.Combine(workspace, ".git")) || Directory.Exists(Path.Combine(workspace, ".git")))
            return workspace;

        using var wtLock = new ExclusiveLock(Path.Combine(dataRoot, "locks", "repo-worktree.lock"));
        if ((await GitProcess.RunAsync(repoPath, "remote", "get-url", "origin")).Code == 0)
            await GitProcess.RunAsync(repoPath, "fetch", "--quiet", "origin", config.Branch);

        var startRevision = "HEAD";
        if ((await GitProcess.RunAsync(repoPath, "rev-parse", "--verify", "--quiet", $"refs/remotes/origin/{config.Branch}")).Code == 0)
            startRevision = $"refs/remotes/origin/{config.Branch}";
        else if ((await GitProcess.RunAsync(repoPath, "rev-parse", "--verify", "--quiet", $"refs/heads/{config.Branch}")).Code == 0)
            startRevision = $"refs/heads/{config.Branch}";

        await GitProcess.RequiredAsync(repoPath, "worktree", "add", "--detach", workspace, startRevision);
        return workspace;
    }

    private static async Task<string> CaptureWorkspaceBaselineAsync(string workspace, bool hasGit)
    {
        if (hasGit)
        {
            var head = await GitProcess.RunAsync(workspace, "rev-parse", "HEAD");
            var status = await GitProcess.RunAsync(workspace, "status", "--porcelain", "-z", "-uall", "--ignored");
            if (head.Code != 0 || status.Code != 0)
                return "unreadable:" + Guid.NewGuid().ToString("N");
            return Hashing.Sha256(head.Stdout.Trim() + "\0" + status.Stdout);
        }

        if (!Directory.Exists(workspace)) return "missing";
        var sb = new StringBuilder();
        foreach (var file in Directory.EnumerateFiles(workspace, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(workspace, file).Replace('\\', '/');
            var bytes = await File.ReadAllBytesAsync(file);
            sb.Append(rel).Append(':').Append(Hashing.Sha256(bytes)).Append('\n');
        }
        return Hashing.Sha256(sb.ToString());
    }

    private static void AppendDeliveryLedger(
        string dataRoot,
        string botId,
        string eventId,
        string opId,
        JsonObject operation,
        string status,
        string? deliveryReference)
    {
        var dir = Path.Combine(dataRoot, "deliveries");
        Directory.CreateDirectory(dir);
        var body = JsonHelp.OptionalString(operation["arguments"] as JsonObject ?? new JsonObject(), "body") ?? "";
        var record = new JsonObject
        {
            ["event_id"] = eventId,
            ["operation_id"] = opId,
            ["capability_id"] = JsonHelp.OptionalString(operation, "capability_id"),
            ["status"] = status,
            ["delivery_reference"] = deliveryReference is null ? null : JsonValue.Create(deliveryReference),
            ["body_sha256"] = Hashing.Sha256(body),
            ["recorded_at_utc"] = DateTimeOffset.UtcNow.ToString("O")
        };
        File.AppendAllText(Path.Combine(dir, SanitizeToken(botId) + ".jsonl"), record.ToJsonString() + "\n", Utf8NoBom);
    }

    private static void AppendPendingRecord(string dataRoot, string botId, string eventId, JsonObject state)
    {
        var dir = Path.Combine(dataRoot, "pending-records");
        Directory.CreateDirectory(dir);
        var record = new JsonObject
        {
            ["event_id"] = eventId,
            ["workspace_path"] = JsonHelp.OptionalString(state, "workspace_path"),
            ["outcome"] = JsonHelp.OptionalString(state, "outcome"),
            ["delivery_status"] = JsonHelp.OptionalString(state, "delivery_status"),
            ["record_sync_note"] = JsonHelp.OptionalString(state, "record_sync_note"),
            ["effects_count"] = (state["effects"] as JsonArray)?.Count ?? 0,
            ["recorded_at_utc"] = DateTimeOffset.UtcNow.ToString("O")
        };
        File.AppendAllText(Path.Combine(dir, SanitizeToken(botId) + ".jsonl"), record.ToJsonString() + "\n", Utf8NoBom);
    }

    private static JsonObject ExecuteClaim(string claimsDir, string eventId, Dictionary<string, string> flags)
    {
        var target = NeedFlag(flags, "target");
        string fileName = target switch
        {
            "operation" => $"op-{SanitizeToken(NeedFlag(flags, "operation-id"))}.json",
            "delivery" => $"delivery-{SanitizeToken(NeedFlag(flags, "operation-id"))}.json",
            "report" => "report.json",
            _ => throw new RuntimeFailure("usage", "Expected --target operation, delivery, or report.")
        };

        Directory.CreateDirectory(claimsDir);
        var markerPath = Path.Combine(claimsDir, fileName);
        try
        {
            using var stream = new FileStream(markerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var payload = new JsonObject
            {
                ["event_id"] = eventId,
                ["target"] = target,
                ["operation_id"] = flags.GetValueOrDefault("operation-id"),
                ["claimed_at_utc"] = DateTimeOffset.UtcNow.ToString("O")
            };
            var bytes = Utf8NoBom.GetBytes(JsonHelp.Write(payload));
            stream.Write(bytes, 0, bytes.Length);
            return new JsonObject
            {
                ["claimed"] = true,
                ["event_id"] = eventId,
                ["target"] = target,
                ["marker"] = markerPath
            };
        }
        catch (IOException)
        {
            return new JsonObject
            {
                ["claimed"] = false,
                ["event_id"] = eventId,
                ["target"] = target,
                ["marker"] = markerPath
            };
        }
    }

    private static JsonObject BuildStatusResponse(string eventDir, string eventId, string botId, string eventKey)
    {
        var statePath = Path.Combine(eventDir, "state.json");
        if (!File.Exists(statePath))
        {
            return new JsonObject
            {
                ["status"] = "new",
                ["event_id"] = eventId,
                ["bot_id"] = botId,
                ["event"] = eventKey
            };
        }
        var state = JsonHelp.ParseObject(File.ReadAllText(statePath, Utf8NoBom));
        var response = BuildTerminalOrCurrentResponse(eventDir, eventId, state);
        var claimsDir = Path.Combine(eventDir, "claims");
        response["claims"] = new JsonObject
        {
            ["report_claimed"] = File.Exists(Path.Combine(claimsDir, "report.json"))
        };
        return response;
    }

    private static JsonObject BuildWaitingOrExecute(string eventDir, string eventId, JsonObject state)
    {
        var opId = JsonHelp.OptionalString(state, "operation_id");
        if (!string.IsNullOrWhiteSpace(opId) && File.Exists(Path.Combine(eventDir, "claims", $"op-{SanitizeToken(opId)}.json")))
        {
            return new JsonObject
            {
                ["status"] = "waiting",
                ["event_id"] = eventId,
                ["operation_id"] = opId,
                ["execution"] = BuildExecutionInfo(state)
            };
        }
        return BuildExecuteResponse(eventId, state);
    }

    private static JsonObject BuildExecuteResponse(string eventId, JsonObject state) => new()
    {
        ["status"] = "execute",
        ["event_id"] = eventId,
        ["step"] = state["step"]?.DeepClone(),
        ["operation_id"] = state["operation_id"]?.DeepClone(),
        ["operation"] = state["operation"]?.DeepClone(),
        ["execution"] = BuildExecutionInfo(state),
        ["record_sync_status"] = JsonHelp.OptionalString(state, "record_sync_status") ?? "not_applicable"
    };

    private static JsonObject StopEvent(
        string eventDir,
        string eventId,
        JsonObject state,
        string stage,
        string reasonCode,
        bool isUsageLimit,
        string fallbackDecision,
        string cause,
        string? outcome = null)
    {
        if (outcome is not null) state["outcome"] = outcome;
        var confirmation = BuildConfirmationStatus(state);
        state["stop"] = new JsonObject
        {
            ["stage"] = stage,
            ["reason_code"] = reasonCode,
            ["is_usage_limit"] = isUsageLimit,
            ["fallback_decision"] = fallbackDecision,
            ["selected_target"] = state["selected_target"]?.DeepClone(),
            ["cause"] = FacadeClient.RedactShort(cause),
            ["confirmation_status"] = confirmation,
            ["stopped_at_utc"] = DateTimeOffset.UtcNow.ToString("O")
        };
        state["phase"] = "stopped";
        SaveStateUnderLock(eventDir, state);
        return BuildTerminalOrCurrentResponse(eventDir, eventId, state);
    }

    private static JsonObject BuildConfirmationStatus(JsonObject state)
    {
        var effects = state["effects"] as JsonArray ?? new JsonArray();
        string externalOpsStatus;
        if (effects.Count == 0)
            externalOpsStatus = "none";
        else if (effects.OfType<JsonObject>().Any(e => JsonHelp.OptionalString(e, "status") == "unknown"))
            externalOpsStatus = "unknown";
        else if (effects.OfType<JsonObject>().Any(e => JsonHelp.OptionalString(e, "status") is "failed" or "unavailable"))
            externalOpsStatus = "partial_or_failed";
        else
            externalOpsStatus = "confirmed";

        var hasJudgment = !string.IsNullOrWhiteSpace(JsonHelp.OptionalString(state, "outcome"))
            || (state["step"]?.GetValue<int>() ?? 0) > 0;
        return new JsonObject
        {
            ["intake"] = "confirmed",
            ["judgment"] = hasJudgment ? "confirmed" : "not_completed",
            ["external_operations"] = externalOpsStatus,
            ["record_sync"] = JsonHelp.OptionalString(state, "record_sync_status") ?? "not_applicable",
            ["delivery"] = JsonHelp.OptionalString(state, "delivery_status") ?? "none"
        };
    }

    private static JsonObject BuildTerminalOrCurrentResponse(string eventDir, string eventId, JsonObject state)
    {
        var phase = GetPhase(state);
        var resp = new JsonObject
        {
            ["status"] = phase,
            ["event_id"] = eventId,
            ["step"] = state["step"]?.DeepClone(),
            ["outcome"] = state["outcome"]?.DeepClone(),
            ["operation_id"] = state["operation_id"]?.DeepClone(),
            ["delivery_status"] = state["delivery_status"]?.DeepClone(),
            ["delivery_reference"] = state["delivery_reference"]?.DeepClone(),
            ["record_sync_status"] = JsonHelp.OptionalString(state, "record_sync_status") ?? "not_applicable",
            ["execution"] = BuildExecutionInfo(state)
        };
        if (phase == "waiting") resp["operation"] = state["operation"]?.DeepClone();
        if (phase == "stopped" && state["stop"] is JsonObject stopObj)
            resp["stop"] = stopObj.DeepClone();
        return resp;
    }

    private static JsonObject BuildExecutionInfo(JsonObject state) => new()
    {
        ["configured"] = state["configured_execution"]?.DeepClone(),
        ["selected"] = new JsonObject
        {
            ["role"] = state["selected_role"]?.DeepClone(),
            ["target"] = state["selected_target"]?.DeepClone()
        },
        ["session_id"] = state["session_id"]?.DeepClone(),
        ["attempts"] = state["attempts"]?.DeepClone() ?? new JsonArray(),
        ["fallback"] = state["fallback"]?.DeepClone()
    };

    private static void RequireActiveTurn(string eventDir, string eventId, JsonObject state, string turnToken)
    {
        if (!File.Exists(Path.Combine(eventDir, "state.json")))
            throw new RuntimeFailure("invalid_state", "Unknown event: " + eventId);
        if (GetPhase(state) != "judging" || state["turn_committed"]?.GetValue<bool>() == true)
            throw new RuntimeFailure("invalid_state", "Event is not in an active uncommitted judging turn.");
        if (!string.Equals(JsonHelp.OptionalString(state, "turn_token"), turnToken, StringComparison.Ordinal))
            throw new RuntimeFailure("invalid_turn_token", "Turn token does not match the active turn.");
    }

    private static string ParseRecordStatus(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "not_applicable";
        if (raw is "synced" or "failed" or "not_applicable") return raw;
        throw new RuntimeFailure("decision", "Invalid --record-status. Expected synced, failed, or not_applicable.");
    }

    private static string ResolveAgentFile(string scratchDir, string rawPath)
    {
        if (Path.IsPathRooted(rawPath))
        {
            var full = Path.GetFullPath(rawPath);
            if (!File.Exists(full))
                throw new RuntimeFailure("usage", "File not found: " + full);
            return full;
        }
        var combined = Path.GetFullPath(Path.Combine(scratchDir, rawPath));
        if (!File.Exists(combined))
            throw new RuntimeFailure("usage", "File not found: " + combined);
        return combined;
    }

    private static string ReadTextFlagOrFile(string scratchDir, IReadOnlyDictionary<string, string> flags, string textKey, string fileKey)
    {
        if (flags.TryGetValue(fileKey, out var filePath) && !string.IsNullOrWhiteSpace(filePath))
        {
            var text = File.ReadAllText(ResolveAgentFile(scratchDir, filePath), Utf8NoBom);
            if (string.IsNullOrWhiteSpace(text))
                throw new RuntimeFailure("usage", $"Empty --{fileKey}");
            return text;
        }
        return NeedFlag(flags, textKey);
    }

    private static JsonObject? ReadOptionalJsonFlagOrFile(string scratchDir, IReadOnlyDictionary<string, string> flags, string inlineKey, string fileKey)
    {
        if (flags.TryGetValue(fileKey, out var path) && !string.IsNullOrWhiteSpace(path))
            return JsonHelp.ParseObject(File.ReadAllText(ResolveAgentFile(scratchDir, path), Utf8NoBom));
        if (flags.TryGetValue(inlineKey, out var raw) && !string.IsNullOrWhiteSpace(raw))
            return JsonHelp.ParseObject(raw);
        return null;
    }

    private static BotCatalog ResolveCatalogFromStateOrFlags(IReadOnlyDictionary<string, string> flags, JsonObject state)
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

    private static string GetPhase(JsonObject state) => JsonHelp.OptionalString(state, "phase") ?? "new";

    private static JsonArray EnsureArray(JsonObject obj, string key)
    {
        if (obj[key] is JsonArray arr) return arr;
        var created = new JsonArray();
        obj[key] = created;
        return created;
    }

    private static JsonObject EnsureObject(JsonObject obj, string key)
    {
        if (obj[key] is JsonObject child) return child;
        var created = new JsonObject();
        obj[key] = created;
        return created;
    }

    private static T WithStateLock<T>(string eventDir, Func<JsonObject, T> action)
    {
        Directory.CreateDirectory(eventDir);
        using var guard = new ExclusiveLock(Path.Combine(eventDir, "state.lock"));
        var statePath = Path.Combine(eventDir, "state.json");
        var state = File.Exists(statePath) ? JsonHelp.ParseObject(File.ReadAllText(statePath, Utf8NoBom)) : new JsonObject();
        return action(state);
    }

    private static JsonObject LoadStateUnderLock(string eventDir) => WithStateLock(eventDir, state => state);

    private static void SaveState(string eventDir, JsonObject state)
    {
        var statePath = Path.Combine(eventDir, "state.json");
        var tmpPath = statePath + ".tmp";
        File.WriteAllText(tmpPath, JsonHelp.Write(state), Utf8NoBom);
        File.Move(tmpPath, statePath, overwrite: true);
    }

    private static void SaveStateUnderLock(string eventDir, JsonObject state) =>
        WithStateLock(eventDir, _ =>
        {
            SaveState(eventDir, state);
            return 0;
        });

    private static string SanitizeToken(string value)
    {
        if (!Regex.IsMatch(value, @"\A[A-Za-z0-9._-]+\z"))
            throw new RuntimeFailure("usage", "Invalid token: " + value);
        return value;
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

    private static string BotUsage() =>
        """
        bot start  --execution-config <file> --data-root <dir> --bot <id> --event <key> --trigger <chat|routine> --text-file <file> [--catalog <file> --reply-to <opId> --facade-cli <path> --repo <path> --branch <name> --timeout-seconds <n>]
        bot status --data-root <dir> --bot <id> --event <key>
        bot claim  --data-root <dir> --bot <id> --event <key> --target <operation|delivery|report> [--operation-id <opId>]
        bot result --execution-config <file> --data-root <dir> --bot <id> --event <key> --result-file <file> [--catalog <file> --facade-cli <path> --repo <path> --branch <name> --timeout-seconds <n>]
        """;

    private static string AgentUsage() =>
        """
        agent record-effect      --data-root <dir> --event-id <id> --turn-token <tok> --kind <kind> --status <succeeded|unknown|failed|unavailable> (--evidence <text> | --evidence-file <path>) [--arguments-file <path> | --arguments-json <json>]
        agent request-operations --data-root <dir> --event-id <id> --turn-token <tok> (--reason <text> | --reason-file <path>) --operations-file <path> [--record-status <synced|failed|not_applicable> --record-note <text>]
        agent complete           --data-root <dir> --event-id <id> --turn-token <tok> --outcome <quiet|uncertain|updated> (--reason <text> | --reason-file <path>) [--record-status <synced|failed|not_applicable> --record-note <text>]
        """;
}
