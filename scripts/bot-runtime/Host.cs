using System.Text;
using System.Text.Json.Nodes;

namespace BotRuntime;

sealed record AcceptRequest(string BotId, string NamespaceName, string EnvironmentName, string Scope, string InputKind, string? SourceRef, string Text, string Trigger, string? CapabilityId);

sealed class RuntimeHost
{
    private static readonly UTF8Encoding Utf8 = new(false);
    private readonly BotCatalog catalog;
    private readonly string dataRoot;
    private readonly string remote;
    private readonly string branch;

    public RuntimeHost(BotCatalog catalog, string dataRoot, string remote, string branch)
    {
        this.catalog = catalog;
        this.dataRoot = dataRoot;
        this.remote = remote;
        this.branch = branch;
    }

    internal BotCatalog Catalog => catalog;

    // CLIは設定しない。公開直前の競合を自己試験が注入するためだけにある。
    public Func<Task>? BeforePush { get; set; }

    public async Task<JsonObject> AcceptAsync(AcceptRequest request)
    {
        var bot = catalog.GetBot(request.BotId);
        RequireToken(request.NamespaceName, "namespace");
        RequireToken(request.EnvironmentName, "environment");
        RequireToken(request.Scope, "scope");
        // 受付原文は証拠なので、記憶ファイル向けの改行整形を掛けない。
        var text = request.Text;
        var textHash = Hashing.Sha256(text);
        Directory.CreateDirectory(Path.Combine(dataRoot, "evidence"));
        await File.WriteAllTextAsync(Path.Combine(dataRoot, "evidence", textHash + ".txt"), text, Utf8);
        var source = request.SourceRef ?? "";
        var key = string.Join('\n', request.NamespaceName, request.EnvironmentName, request.BotId, request.Scope, request.InputKind, source);
        using var sourceLock = new ExclusiveLock(Path.Combine(dataRoot, "locks", "source-" + Hashing.Short(key) + ".lock"));
        var intakeId = string.IsNullOrEmpty(source) ? "in_" + Guid.NewGuid().ToString("N")[..16] : "in_" + Hashing.Short(key);
        using var intakeLock = new ExclusiveLock(Path.Combine(dataRoot, "locks", "intake-" + intakeId + ".lock"));
        IntakeState? existing;
        try
        {
            existing = await TryLoadAsync(intakeId);
        }
        catch (RuntimeFailure ex) when (ex.Code == "remote_mismatch")
        {
            // 別の公開先のcacheを、未存在の受付として扱わない。
            return Blocked(null, ex.Code, "stop");
        }
        if (existing is not null)
        {
            if (!string.Equals(existing.TextHash, textHash, StringComparison.Ordinal))
                return Blocked(existing, "source_conflict", "stop");
            if (existing.InputKind == "registered_view") return await DisplayAsync(existing, bot);
            return Current(existing);
        }

        var state = new IntakeState
        {
            IntakeId = intakeId,
            NamespaceName = request.NamespaceName,
            EnvironmentName = request.EnvironmentName,
            BotId = request.BotId,
            Scope = request.Scope,
            InputKind = request.InputKind,
            SourceRef = source,
            Text = text,
            TextHash = textHash,
            Trigger = request.Trigger,
            Progress = "preserved"
        };
        state.EvidenceRefs.Add("intake");
        Save(state);
        if (request.InputKind == "registered_view") return await DisplayAsync(state, bot);
        if (request.InputKind == "registered_fetch") return await PlanRegisteredFetchAsync(state, bot, request.CapabilityId);
        await CreateDecisionRequestAsync(state, bot);
        return Blocked(state, "decision_required", "submit_decision");
    }

    public async Task<JsonObject> SubmitDecisionAsync(string intakeId, string decisionJson)
    {
        RequireRuntimeId(intakeId, "in_");
        var rawHash = Hashing.Sha256(decisionJson);
        await PreserveDecisionAsync(rawHash, decisionJson);
        using var intakeLock = new ExclusiveLock(Path.Combine(dataRoot, "locks", "intake-" + intakeId + ".lock"));
        var state = await LoadRequiredAsync(intakeId);
        var bot = catalog.GetBot(state.BotId);
        var decision = JsonHelp.ParseObject(decisionJson);
        if (JsonHelp.RequiredString(decision, "decision_request_id") != state.DecisionRequestId)
            return Blocked(state, "decision_mismatch", "stop");
        if (JsonHelp.RequiredString(decision, "context_revision") != state.ContextRevision)
            return Blocked(state, "context_mismatch", "stop");
        if (string.IsNullOrWhiteSpace(JsonHelp.OptionalString(decision, "reason")))
            return Blocked(state, "decision_invalid", "stop");
        string hash;
        try
        {
            _ = JsonHelp.RequiredArray(decision, "facts");
            hash = DecisionInspect.Hash(decision);
        }
        catch (RuntimeFailure ex) when (ex.Code is "json" or "decision")
        {
            // 欠けた配列や操作項目は、意味を補わず判断不正として返す。
            return Blocked(state, "decision_invalid", "stop");
        }
        if (state.DecisionHash is not null && state.DecisionHash != hash)
            return Blocked(state, "decision_conflict", "stop");
        if (state.DecisionHash == hash)
            return await PublishPreparedAsync(state, "decision", hash);
        try
        {
            Adopt(state, bot, decision, hash, "model", rawHash);
        }
        catch (RuntimeFailure ex)
        {
            state.Progress = "blocked";
            state.BlockCode = ex.Code;
            Save(state);
            return Blocked(state, ex.Code, "stop");
        }
        return await PublishPreparedAsync(state, "decision", hash);
    }

    public async Task<JsonObject> ReturnResultAsync(string intakeId, string operationId, string resultJson)
    {
        RequireRuntimeId(intakeId, "in_");
        RequireRuntimeId(operationId, "op_");
        var rawHash = Hashing.Sha256(resultJson);
        var rawPath = PathSafety.Combine(dataRoot, "results/" + operationId + "/" + rawHash + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(rawPath)!);
        await File.WriteAllTextAsync(rawPath, resultJson, Utf8);
        using var intakeLock = new ExclusiveLock(Path.Combine(dataRoot, "locks", "intake-" + intakeId + ".lock"));
        var state = await LoadRequiredAsync(intakeId);
        var operation = state.Operations.FirstOrDefault(item => item.OperationId == operationId);
        if (operation is null) return Blocked(state, "unknown_operation", "stop");
        if (catalog.IsReplyCapability(operation.CapabilityId))
            return Blocked(state, "delivery_use_record_delivery", "record_delivery");
        try
        {
            if (operation.State is not ("handed_off" or "result_recorded"))
                throw new RuntimeFailure("result_not_handed_off", "Result arrived before the operation was handed off.");
            var result = JsonHelp.ParseObject(resultJson);
            if (JsonHelp.RequiredString(result, "operation_id") != operationId) throw new RuntimeFailure("result_mismatch", "Result operation id differs.");
            if (JsonHelp.RequiredString(result, "capability_id") != operation.CapabilityId) throw new RuntimeFailure("result_mismatch", "Result capability differs.");
            if (JsonHelp.RequiredString(result, "namespace") != state.NamespaceName || JsonHelp.RequiredString(result, "environment") != state.EnvironmentName)
                throw new RuntimeFailure("environment_mismatch", "Result environment differs from the intake.");
            if (JsonHelp.RequiredString(result, "request_hash") != operation.ContentHash) throw new RuntimeFailure("result_mismatch", "Result request hash differs.");
            var status = JsonHelp.RequiredString(result, "status");
            if (status is not ("succeeded" or "failed" or "unavailable" or "unknown"))
                throw new RuntimeFailure("result_status", "Unsupported result status: " + status);
            var body = JsonHelp.OptionalString(result, "body") ?? "";
            // 同一性は受け取った結果原文。statusとbodyが同じでも、外部参照が違えば別結果。
            var resultHash = rawHash;
            if (operation.ResultHash is not null && operation.ResultHash != resultHash)
            {
                state.Progress = "blocked";
                state.BlockCode = "result_conflict";
                Save(state);
                return Blocked(state, "result_conflict", "stop");
            }
            if (operation.ResultHash == resultHash && operation.State == "result_recorded")
                return await ContinueRecordedResultAsync(state);
            operation.ResultStatus = status;
            operation.ResultHash = resultHash;
            operation.ResultBody = body;
            operation.ResultRawHash = rawHash;
            operation.State = "result_recorded";
            var evidenceId = "result-" + operationId;
            if (!state.EvidenceRefs.Contains(evidenceId)) state.EvidenceRefs.Add(evidenceId);
            if (status != "succeeded" && catalog.GetDeclaredCapability(operation.CapabilityId).Effect == CapabilityEffect.Read)
            {
                // 未取得を前提に古い計画の後続操作を実行せず、同じ受付の実結果から判断し直す。
                foreach (var pending in state.Operations.Skip(state.NextIndex)) pending.State = "superseded";
                state.NextIndex = state.Operations.Count;
                state.HandedOffOperationId = null;
                await CreateDecisionRequestAsync(state, catalog.GetBot(state.BotId));
            }
            else if (status == "succeeded" && state.NextIndex >= state.Operations.Count && state.Continuation == "judge")
                await CreateDecisionRequestAsync(state, catalog.GetBot(state.BotId));
            Save(state);
            var published = await PublishPreparedAsync(state, "result-" + operationId, resultHash);
            if (published["code"]?.GetValue<string>() == "result_recorded")
                return await PublishNextHandoffAsync(await LoadRequiredAsync(intakeId));
            return published;
        }
        catch (RuntimeFailure ex)
        {
            state.Progress = "blocked";
            state.BlockCode = ex.Code;
            Save(state);
            return Blocked(state, ex.Code, "stop");
        }
    }

    public async Task<JsonObject> ResumeAsync(string intakeId)
    {
        RequireRuntimeId(intakeId, "in_");
        using var intakeLock = new ExclusiveLock(Path.Combine(dataRoot, "locks", "intake-" + intakeId + ".lock"));
        return Current(await LoadRequiredAsync(intakeId));
    }

    public async Task<JsonObject> RecoverPublicationAsync(string transactionId)
    {
        RequireRuntimeId(transactionId, "tx_");
        var writesPath = PathSafety.Combine(dataRoot, "transactions/" + transactionId + "/writes.json");
        if (!File.Exists(writesPath)) throw new RuntimeFailure("unknown_transaction", "Transaction writes are not preserved: " + transactionId);
        var writes = ReadWrites(writesPath);
        var publication = JsonHelp.ParseObject(writes["runtime/publications/" + transactionId + ".json"]);
        var intakeId = JsonHelp.RequiredString(publication, "intake_id");
        using var intakeLock = new ExclusiveLock(Path.Combine(dataRoot, "locks", "intake-" + intakeId + ".lock"));
        var request = new PublishRequest(intakeId, transactionId, JsonHelp.RequiredString(publication, "content_hash"), writes, ReadMap(JsonHelp.RequiredObject(publication, "required_hashes")));
        var outcome = await Publisher().PublishAsync(request);
        var snapshot = IntakeState.FromJson(JsonHelp.ParseObject(writes["runtime/records/intakes/" + intakeId + ".json"]));
        var transaction = snapshot.Transactions.First(item => item.TransactionId == transactionId);
        transaction.State = "published";
        transaction.PublishedCommit = outcome.Commit;
        // 回復の応答は実行指示にしない。いまの公開失敗だけをスナップショットの進行へ戻す。
        var local = await TryLoadLocalAsync(intakeId);
        if (local is not null && !IsCurrentPublicationFailure(local, snapshot, transactionId))
        {
            var localTransaction = local.Transactions.FirstOrDefault(item => item.TransactionId == transactionId);
            if (localTransaction is not null)
            {
                localTransaction.State = "published";
                localTransaction.PublishedCommit = outcome.Commit;
                Save(local);
            }
            return Blocked(local, "publication_recovered", "reconcile_result");
        }
        Save(snapshot);
        return Blocked(snapshot, "publication_recovered", "reconcile_result");
    }

    public async Task<JsonObject> RecordDeliveryAsync(string operationId, string evidenceJson)
    {
        var evidence = JsonHelp.ParseObject(evidenceJson);
        RequireRuntimeId(operationId, "op_");
        if (JsonHelp.RequiredString(evidence, "operation_id") != operationId)
            throw new RuntimeFailure("delivery_mismatch", "Delivery evidence names another operation.");
        var intakeId = await FindIntakeForOperationAsync(operationId);
        using var intakeLock = new ExclusiveLock(Path.Combine(dataRoot, "locks", "intake-" + intakeId + ".lock"));
        var state = await LoadRequiredAsync(intakeId);
        var operation = state.Operations.First(item => item.OperationId == operationId);
        if (!catalog.IsReplyCapability(operation.CapabilityId)) throw new RuntimeFailure("delivery_mismatch", "Delivery evidence is only attached to a reply capability.");
        if (operation.State != "handed_off") throw new RuntimeFailure("delivery_not_handed_off", "Delivery evidence arrived before the reply was handed off.");
        var body = JsonHelp.RequiredString(operation.Arguments, "body");
        var bodyHash = Hashing.Sha256(body);
        if (JsonHelp.RequiredString(evidence, "body_sha256") != bodyHash)
            throw new RuntimeFailure("delivery_mismatch", "Delivery evidence does not match the reply body.");
        var statement = JsonHelp.RequiredString(evidence, "statement");
        var duplicate = state.DeliveryNotes.Any(item => item.OperationId == operationId && item.BodySha256 == bodyHash && item.Statement == statement);
        if (duplicate && state.Transactions.Any(item => item.Purpose == "delivery-" + operationId && item.State == "published"))
            return Finished(state, "delivery_already_recorded");
        if (!duplicate)
        {
            state.DeliveryNotes.Add(new DeliveryNote { OperationId = operationId, BodySha256 = bodyHash, Statement = statement });
            Save(state);
        }
        var published = await PublishPreparedAsync(state, "delivery-" + operationId, bodyHash + "\n" + statement);
        if (published["kind"]?.GetValue<string>() == "blocked") return published;
        return Finished(await LoadRequiredAsync(state.IntakeId), "delivery_recorded");
    }

    private async Task<JsonObject> DisplayAsync(IntakeState state, BotDefinition bot)
    {
        var viewId = state.Scope;
        if (!bot.Resources.Contains(viewId)) return Blocked(state, "unknown_view", "stop");
        try
        {
            var text = await Publisher().ReadOriginTextAsync(catalog.GetResource(viewId).RelativePath);
            state.Progress = "completed";
            state.BlockCode = null;
            Save(state);
            return new JsonObject
            {
                ["kind"] = "display_view",
                ["intake_id"] = state.IntakeId,
                ["view_id"] = viewId,
                ["revision"] = Hashing.Sha256(ResourceText(text)),
                ["body"] = ResourceText(text)
            };
        }
        catch (RuntimeFailure ex)
        {
            state.Progress = "blocked";
            state.BlockCode = ex.Code;
            Save(state);
            return Blocked(state, ex.Code, "stop");
        }
    }

    private async Task<JsonObject> PlanRegisteredFetchAsync(IntakeState state, BotDefinition bot, string? capabilityId)
    {
        if (!catalog.AllowsRegisteredFetch(bot, capabilityId))
            return Blocked(state, "capability_forbidden", "stop");
        JsonObject arguments;
        if (state.Text.TrimStart().StartsWith('{'))
        {
            try { arguments = JsonNode.Parse(state.Text) as JsonObject ?? new JsonObject(); }
            catch (System.Text.Json.JsonException) { arguments = new JsonObject(); }
        }
        else
        {
            arguments = new JsonObject();
        }
        await CreateDecisionRequestAsync(state, bot);
        var decision = new JsonObject
        {
            ["decision_request_id"] = state.DecisionRequestId,
            ["context_revision"] = state.ContextRevision,
            ["reason"] = "registered route",
            ["facts"] = new JsonArray(),
            ["memory_updates"] = new JsonArray(),
            ["operations"] = new JsonArray(new JsonObject
            {
                ["local_key"] = "fetch",
                ["capability_id"] = capabilityId,
                ["arguments"] = arguments
            }),
            ["continuation"] = "complete"
        };
        var decisionJson = decision.ToJsonString();
        var rawHash = Hashing.Sha256(decisionJson);
        await PreserveDecisionAsync(rawHash, decisionJson);
        var hash = DecisionInspect.Hash(decision);
        try
        {
            Adopt(state, bot, decision, hash, "registered_route", rawHash);
        }
        catch (RuntimeFailure ex)
        {
            state.Progress = "blocked";
            state.BlockCode = ex.Code;
            Save(state);
            return Blocked(state, ex.Code, "stop");
        }
        return await PublishPreparedAsync(state, "decision", hash);
    }

    private async Task CreateDecisionRequestAsync(IntakeState state, BotDefinition bot)
    {
        var attempt = state.Operations.Count + 1;
        var requestId = "dr_" + Hashing.Short(state.IntakeId + "\n" + attempt);
        var directory = Path.Combine(dataRoot, "requests", requestId);
        Directory.CreateDirectory(directory);
        var readSet = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var resourceId in bot.Resources.Order(StringComparer.Ordinal))
        {
            var text = ResourceText(await Publisher().ReadOriginTextAsync(catalog.GetResource(resourceId).RelativePath));
            await File.WriteAllTextAsync(Path.Combine(directory, resourceId + ".txt"), text, Utf8);
            readSet[resourceId] = Hashing.Sha256(text);
        }
        state.ReadSet.Clear();
        state.ExpectedHashes.Clear();
        foreach (var pair in readSet)
        {
            state.ReadSet[pair.Key] = pair.Value;
            state.ExpectedHashes[pair.Key] = pair.Value;
        }
        state.DecisionRequestId = requestId;
        state.PolicySnapshotHash = null;
        state.ContextRevision = ContextRevision(state);
        state.DecisionHash = null;
        state.Continuation = null;
        state.Progress = "needs_decision";
        state.BlockCode = null;
        Save(state);
    }

    private void Adopt(IntakeState state, BotDefinition bot, JsonObject decision, string decisionHash, string origin, string rawHash)
    {
        var continuation = JsonHelp.RequiredString(decision, "continuation");
        if (continuation is not ("complete" or "judge"))
            throw new RuntimeFailure("decision_invalid", "Continuation must be complete or judge.");
        var bases = ReadBaseTexts(state, bot);
        var updated = MemoryDiff.Apply(catalog, bot, bases, JsonHelp.RequiredArray(decision, "memory_updates"), state.EvidenceRefs);
        var operations = new List<OperationState>();
        foreach (var node in JsonHelp.RequiredArray(decision, "operations"))
        {
            var item = node as JsonObject ?? throw new RuntimeFailure("decision_invalid", "Operation must be an object.");
            var capabilityId = JsonHelp.RequiredString(item, "capability_id");
            var intakeTrigger = string.IsNullOrWhiteSpace(state.Trigger) ? null : state.Trigger;
            if (!bot.AllowedCapabilities(catalog, intakeTrigger).Contains(capabilityId))
                throw new RuntimeFailure("capability_forbidden", "Capability is not registered: " + capabilityId);
            var capability = catalog.GetDeclaredCapability(capabilityId);
            var localKey = JsonHelp.RequiredString(item, "local_key");
            var arguments = JsonHelp.CloneObject(JsonHelp.RequiredObject(item, "arguments"));
            RequireArguments(capability, arguments);
            operations.Add(new OperationState
            {
                OperationId = "op_" + Hashing.Short(state.DecisionRequestId + "\n" + localKey),
                LocalKey = localKey,
                CapabilityId = capabilityId,
                Origin = origin,
                Arguments = arguments,
                ContentHash = Hashing.Sha256(capabilityId + "\n" + arguments.ToJsonString()),
                State = "planned"
            });
        }
        if (operations.Select(item => item.LocalKey).Distinct(StringComparer.Ordinal).Count() != operations.Count)
            throw new RuntimeFailure("decision_invalid", "Operation local keys must be unique.");
        var replyCount = operations.Count(item => catalog.IsReplyCapability(item.CapabilityId));
        if (replyCount > 1 || (replyCount == 1 && !catalog.IsReplyCapability(operations[^1].CapabilityId)))
            throw new RuntimeFailure("reply_order", "A reply capability must be the only final operation.");
        if (continuation == "judge" && (replyCount > 0 || operations.Count == 0))
            throw new RuntimeFailure("decision_invalid", "A follow-up judgment needs preceding non-reply operations.");
        foreach (var resourceId in updated.Keys)
        {
            var text = ResourceText(updated[resourceId]);
            updated[resourceId] = text;
            var applied = Path.Combine(dataRoot, "requests", state.DecisionRequestId!, "applied");
            Directory.CreateDirectory(applied);
            File.WriteAllText(Path.Combine(applied, resourceId + ".txt"), text, Utf8);
        }
        state.Operations.AddRange(operations);
        state.DecisionHash = decisionHash;
        state.DecisionRawHash = rawHash;
        state.Continuation = continuation;
        state.ExpectedHashes.Clear();
        foreach (var resourceId in bot.Resources)
            state.ExpectedHashes[resourceId] = Hashing.Sha256(updated[resourceId]);
        state.Progress = "plan_ready";
        state.BlockCode = null;
        Save(state);
    }

    private async Task<JsonObject> PublishPreparedAsync(IntakeState state, string purpose, string semanticHash)
    {
        var transactionId = "tx_" + Hashing.Short(TransactionMaterial(state, purpose, semanticHash));
        var existing = state.Transactions.FirstOrDefault(item => item.TransactionId == transactionId);
        if (existing?.State == "published") return Current(state);
        var writes = LoadOrCreateWrites(state, transactionId, purpose, semanticHash);
        var publication = JsonHelp.ParseObject(writes["runtime/publications/" + transactionId + ".json"]);
        var request = new PublishRequest(state.IntakeId, transactionId, JsonHelp.RequiredString(publication, "content_hash"), writes, ReadMap(JsonHelp.RequiredObject(publication, "required_hashes")));
        try
        {
            var outcome = await Publisher().PublishAsync(request);
            var snapshot = IntakeState.FromJson(JsonHelp.ParseObject(writes["runtime/records/intakes/" + state.IntakeId + ".json"]));
            var transaction = snapshot.Transactions.First(item => item.TransactionId == transactionId);
            transaction.State = "published";
            transaction.PublishedCommit = outcome.Commit;
            if (snapshot.Progress != "blocked") snapshot.BlockCode = null;
            Save(snapshot);
            if (snapshot.Progress == "blocked") return Blocked(snapshot, snapshot.BlockCode ?? "blocked", "stop");
            if (snapshot.Progress == "needs_decision") return Blocked(snapshot, "decision_required", "submit_decision");
            if (snapshot.Progress == "result_recorded") return Blocked(snapshot, "result_recorded", "return_result");
            return ActionForHandoff(snapshot, catalog);
        }
        catch (RuntimeFailure ex)
        {
            state.Progress = "blocked";
            state.BlockCode = ex.Code;
            var transaction = state.Transactions.FirstOrDefault(item => item.TransactionId == transactionId);
            if (transaction is null)
                state.Transactions.Add(new TransactionState { TransactionId = transactionId, Purpose = purpose, ContentHash = JsonHelp.RequiredString(publication, "content_hash"), State = "publication_blocked" });
            else transaction.State = "publication_blocked";
            Save(state);
            return Blocked(state, ex.Code, "recover_publication");
        }
    }

    private Dictionary<string, string> LoadOrCreateWrites(IntakeState state, string transactionId, string purpose, string semanticHash)
    {
        var path = Path.Combine(dataRoot, "transactions", transactionId, "writes.json");
        if (File.Exists(path)) return ReadWrites(path);
        var committed = IntakeState.FromJson(JsonHelp.ParseObject(JsonHelp.Write(state.ToJson())));
        if (purpose is "decision" || purpose.StartsWith("handoff-", StringComparison.Ordinal)) MarkNextHandoff(committed, catalog);
        else if (purpose.StartsWith("result-", StringComparison.Ordinal)) MarkAfterResult(committed);
        // 判断の公開は、採用前の読取集合と照合する。次操作は、その判断自身が公開した記憶を基準にする。
        Dictionary<string, string> required;
        if (purpose == "decision") required = MapHashes(state.ReadSet);
        else if (purpose.StartsWith("handoff-", StringComparison.Ordinal)) required = MapHashes(state.ExpectedHashes);
        else required = new Dictionary<string, string>(StringComparer.Ordinal);
        var contentHash = Hashing.Sha256(purpose + "\n" + semanticHash + "\n" + string.Join('\n', required.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value)));
        committed.Transactions.RemoveAll(item => item.TransactionId == transactionId);
        committed.Transactions.Add(new TransactionState { TransactionId = transactionId, Purpose = purpose, ContentHash = contentHash, State = "committed" });
        var writes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["runtime/records/intakes/" + state.IntakeId + ".json"] = JsonHelp.Write(committed.ToJson()),
            ["runtime/publications/" + transactionId + ".json"] = JsonHelp.Write(new JsonObject
            {
                ["transaction_id"] = transactionId,
                ["purpose"] = purpose,
                ["intake_id"] = state.IntakeId,
                ["content_hash"] = contentHash,
                ["required_hashes"] = Map(required)
            })
        };
        if (purpose.StartsWith("result-", StringComparison.Ordinal))
        {
            var recorded = state.Operations.First(item => item.OperationId == purpose["result-".Length..]);
            if (string.IsNullOrWhiteSpace(recorded.ResultRawHash)) throw new RuntimeFailure("result_missing", "Result publication has no raw evidence.");
            var rawRelative = "results/" + recorded.OperationId + "/" + recorded.ResultRawHash + ".json";
            writes["runtime/evidence/" + rawRelative] = File.ReadAllText(PathSafety.Combine(dataRoot, rawRelative), Utf8);
        }
        if (purpose == "decision")
        {
            if (string.IsNullOrWhiteSpace(state.DecisionRawHash)) throw new RuntimeFailure("decision_missing", "Decision publication has no raw evidence.");
            var relative = "decisions/" + state.DecisionRawHash + ".json";
            writes["runtime/evidence/" + relative] = File.ReadAllText(PathSafety.Combine(dataRoot, relative), Utf8);
            foreach (var pair in state.ExpectedHashes)
            {
                if (state.ReadSet.TryGetValue(pair.Key, out var before) && before == pair.Value) continue;
                writes[catalog.GetResource(pair.Key).RelativePath] = ReadApplied(state, pair.Key);
            }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WriteMap(path, writes);
        return writes;
    }

    private static void MarkNextHandoff(IntakeState state, BotCatalog catalog)
    {
        if (state.NextIndex >= state.Operations.Count)
        {
            state.Progress = "completed";
            state.HandedOffOperationId = null;
            return;
        }
        var operation = state.Operations[state.NextIndex];
        var capability = catalog.GetDeclaredCapability(operation.CapabilityId);
        // 能力別の検査が無い書込みは、成功したことにして渡さない。
        if (capability.Effect == CapabilityEffect.Write)
        {
            state.Progress = "blocked";
            state.BlockCode = "capability_uninspected";
            state.HandedOffOperationId = null;
            return;
        }
        operation.State = "handed_off";
        state.HandedOffOperationId = operation.OperationId;
        state.NextIndex++;
        if (catalog.IsReplyCapability(operation.CapabilityId))
        {
            state.Progress = "completed";
            state.UnconfirmedReplyOperationId = operation.OperationId;
        }
        else state.Progress = "waiting_result";
    }

    private static void MarkAfterResult(IntakeState state)
    {
        var current = state.Operations.LastOrDefault(item => item.State == "result_recorded");
        if (current is null) throw new RuntimeFailure("result_missing", "Result publication has no recorded result.");
        if (state.Progress == "needs_decision") return;
        if (current.ResultStatus != "succeeded")
        {
            state.Progress = "blocked";
            state.BlockCode = "operation_" + current.ResultStatus;
            state.HandedOffOperationId = null;
            return;
        }
        if (state.NextIndex >= state.Operations.Count)
        {
            state.Progress = "completed";
            state.HandedOffOperationId = null;
            return;
        }
        // 次の引渡しは別の公開にする。ここは結果だけを残す。
        state.Progress = "result_recorded";
        state.BlockCode = null;
        state.HandedOffOperationId = null;
    }

    private JsonObject Current(IntakeState state)
    {
        if (state.Progress == "blocked") return Blocked(state, state.BlockCode ?? "blocked", "stop");
        if (state.Progress == "needs_decision") return Blocked(state, "decision_required", "submit_decision");
        if (state.Progress == "result_recorded") return Blocked(state, "result_recorded", "return_result");
        if (state.HandedOffOperationId is not null)
        {
            var handed = state.Operations.First(item => item.OperationId == state.HandedOffOperationId);
            if (handed.State == "handed_off")
            {
                if (catalog.IsReplyCapability(handed.CapabilityId)) return Finished(state, "reply_unconfirmed");
                var blocked = Blocked(state, "handoff_unconfirmed", "reconcile_result");
                blocked["operation_id"] = handed.OperationId;
                return blocked;
            }
        }
        if (state.UnconfirmedReplyOperationId is not null) return Finished(state, "reply_unconfirmed");
        if (state.Progress == "completed") return Finished(state, "completed");
        return Blocked(state, "not_runnable", "stop");
    }

    private static JsonObject ActionForHandoff(IntakeState state, BotCatalog catalog)
    {
        if (state.HandedOffOperationId is null) return Finished(state, state.Operations.Count == 0 ? "memory_saved" : "completed");
        var operation = state.Operations.First(item => item.OperationId == state.HandedOffOperationId);
        if (operation.State != "handed_off") return Finished(state, "completed");
        if (catalog.IsReplyCapability(operation.CapabilityId))
        {
            return new JsonObject
            {
                ["kind"] = "present_native_reply",
                ["intake_id"] = state.IntakeId,
                ["operation_id"] = operation.OperationId,
                ["body"] = JsonHelp.RequiredString(operation.Arguments, "body")
            };
        }
        return new JsonObject
        {
            ["kind"] = "execute_operation",
            ["intake_id"] = state.IntakeId,
            ["operation_id"] = operation.OperationId,
            ["capability_id"] = operation.CapabilityId,
            ["origin"] = operation.Origin,
            ["arguments"] = JsonHelp.CloneObject(operation.Arguments)
        };
    }

    private Dictionary<string, string> ReadBaseTexts(IntakeState state, BotDefinition bot)
    {
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var resourceId in bot.Resources)
        {
            var path = Path.Combine(dataRoot, "requests", state.DecisionRequestId!, resourceId + ".txt");
            if (!File.Exists(path)) throw new RuntimeFailure("read_failed", "Preserved base text is missing: " + resourceId);
            var text = ResourceText(File.ReadAllText(path, Utf8));
            if (Hashing.Sha256(text) != state.ReadSet[resourceId])
                throw new RuntimeFailure("premise_changed", "Preserved base text no longer matches the decision premise.");
            texts[resourceId] = text;
        }
        return texts;
    }

    private string ReadApplied(IntakeState state, string resourceId)
    {
        var path = Path.Combine(dataRoot, "requests", state.DecisionRequestId!, "applied", resourceId + ".txt");
        if (!File.Exists(path)) throw new RuntimeFailure("memory", "Applied resource text is missing: " + resourceId);
        var text = ResourceText(File.ReadAllText(path, Utf8));
        if (Hashing.Sha256(text) != state.ExpectedHashes[resourceId])
            throw new RuntimeFailure("memory", "Applied resource text does not match the expected hash.");
        return text;
    }

    private static void RequireArguments(CapabilityDefinition capability, JsonObject arguments) =>
        BotCatalog.ValidateArguments(capability, arguments);

    private async Task PreserveDecisionAsync(string rawHash, string decisionJson)
    {
        var path = PathSafety.Combine(dataRoot, "decisions/" + rawHash + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, decisionJson, Utf8);
    }

    public async Task BindPolicySnapshotAsync(string intakeId, string policyFile)
    {
        RequireRuntimeId(intakeId, "in_");
        var text = await File.ReadAllTextAsync(policyFile, Utf8);
        var hash = Hashing.Sha256(text);
        using var intakeLock = new ExclusiveLock(Path.Combine(dataRoot, "locks", "intake-" + intakeId + ".lock"));
        var state = await LoadRequiredAsync(intakeId);
        if (state.Progress != "needs_decision" || string.IsNullOrWhiteSpace(state.DecisionRequestId))
            throw new RuntimeFailure("decision_mismatch", "Policy snapshot requires an open decision request.");
        var directory = Path.Combine(dataRoot, "requests", state.DecisionRequestId);
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "policy.snapshot.txt"), text, Utf8);
        await File.WriteAllTextAsync(Path.Combine(directory, "policy.path"), policyFile, Utf8);
        state.PolicySnapshotHash = hash;
        state.ContextRevision = ContextRevision(state);
        Save(state);
    }

    public async Task<JsonObject> SubmitAgentDecisionAsync(string intakeId, string decisionJson, string stdout, string stderr, int exitCode)
    {
        RequireRuntimeId(intakeId, "in_");
        var state = await LoadRequiredAsync(intakeId);
        var directory = Path.Combine(dataRoot, "agent", state.DecisionRequestId ?? "none");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "stdout.txt"), stdout, Utf8);
        await File.WriteAllTextAsync(Path.Combine(directory, "stderr.txt"), stderr, Utf8);
        await File.WriteAllTextAsync(Path.Combine(directory, "exit.txt"), exitCode.ToString(), Utf8);
        await File.WriteAllTextAsync(Path.Combine(directory, "decision.json"), decisionJson, Utf8);
        if (exitCode != 0) return Blocked(state, "agent_exit", "stop");
        try
        {
            _ = JsonHelp.ParseObject(decisionJson);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or RuntimeFailure)
        {
            // コードフェンスや欠損を補って採用しない。原文はそのまま残す。
            await PreserveDecisionAsync(Hashing.Sha256(decisionJson), decisionJson);
            return Blocked(state, "decision_invalid", "stop");
        }
        return await SubmitDecisionAsync(intakeId, decisionJson);
    }

    private async Task<JsonObject> ContinueRecordedResultAsync(IntakeState state)
    {
        if (state.Progress is "blocked" or "needs_decision" or "completed") return Current(state);
        if (state.HandedOffOperationId is not null)
        {
            var handed = state.Operations.First(item => item.OperationId == state.HandedOffOperationId);
            if (handed.State == "handed_off") return Current(state);
        }
        if (state.Progress == "result_recorded") return await PublishNextHandoffAsync(state);
        return Current(state);
    }

    private async Task<JsonObject> PublishNextHandoffAsync(IntakeState state)
    {
        if (state.NextIndex >= state.Operations.Count) return Current(state);
        if (!await PremiseHoldsAsync(state))
        {
            state.Progress = "blocked";
            state.BlockCode = "premise_changed";
            Save(state);
            return Blocked(state, "premise_changed", "stop");
        }
        var operation = state.Operations[state.NextIndex];
        return await PublishPreparedAsync(state, "handoff-" + operation.OperationId, operation.ContentHash);
    }

    private async Task<bool> PremiseHoldsAsync(IntakeState state)
    {
        // 次操作の基準は、判断が公開したあとの期待ハッシュ。採用前の読取集合と比較すると、自分の更新で止まる。
        if (state.ExpectedHashes.Count == 0) return false;
        foreach (var pair in state.ExpectedHashes)
        {
            var relative = catalog.GetResource(pair.Key).RelativePath;
            try
            {
                var text = ResourceText(await Publisher().ReadOriginTextAsync(relative));
                if (!string.Equals(Hashing.Sha256(text), pair.Value, StringComparison.Ordinal)) return false;
            }
            catch (RuntimeFailure ex) when (ex.Code == "read_failed")
            {
                return false;
            }
        }
        if (string.IsNullOrWhiteSpace(state.PolicySnapshotHash)) return true;
        var pathFile = Path.Combine(dataRoot, "requests", state.DecisionRequestId ?? "", "policy.path");
        if (!File.Exists(pathFile)) return false;
        var policyFile = (await File.ReadAllTextAsync(pathFile, Utf8)).Trim();
        if (!File.Exists(policyFile)) return false;
        var policy = await File.ReadAllTextAsync(policyFile, Utf8);
        return string.Equals(Hashing.Sha256(policy), state.PolicySnapshotHash, StringComparison.Ordinal);
    }

    private async Task<IntakeState?> TryLoadLocalAsync(string intakeId)
    {
        var path = Path.Combine(dataRoot, "intakes", intakeId + ".json");
        if (!File.Exists(path)) return null;
        return IntakeState.FromJson(JsonHelp.ParseObject(await File.ReadAllTextAsync(path, Utf8)));
    }

    private static readonly string[] SurvivingStops = ["result_mismatch", "premise_changed", "capability_uninspected", "capability_forbidden", "decision_conflict", "decision_invalid", "operation_failed", "operation_unavailable", "operation_unknown"];

    private static bool IsCurrentPublicationFailure(IntakeState local, IntakeState snapshot, string transactionId)
    {
        var localTransaction = local.Transactions.FirstOrDefault(item => item.TransactionId == transactionId);
        // 公開そのものの失敗だけを戻す。結果不一致などの停止は、公開未了の間に起きていても残す。
        return localTransaction?.State == "publication_blocked" && !HasNewerRecord(local, snapshot);
    }

    private static bool HasNewerRecord(IntakeState local, IntakeState snapshot)
    {
        if (!string.IsNullOrEmpty(local.BlockCode) && SurvivingStops.Contains(local.BlockCode) && local.BlockCode != snapshot.BlockCode)
            return true;
        if (local.DecisionRequestId != snapshot.DecisionRequestId) return true;
        if (local.Operations.Count > snapshot.Operations.Count) return true;
        if (local.Transactions.Count > snapshot.Transactions.Count) return true;
        if (local.DeliveryNotes.Count > snapshot.DeliveryNotes.Count) return true;
        if (local.EvidenceRefs.Count > snapshot.EvidenceRefs.Count) return true;
        if (local.NextIndex > snapshot.NextIndex) return true;
        var count = Math.Min(local.Operations.Count, snapshot.Operations.Count);
        for (var i = 0; i < count; i++)
        {
            if (local.Operations[i].ResultHash is not null && local.Operations[i].ResultHash != snapshot.Operations[i].ResultHash)
                return true;
            if (local.Operations[i].State == "result_recorded" && snapshot.Operations[i].State != "result_recorded")
                return true;
        }
        return false;
    }

    private static string TransactionMaterial(IntakeState state, string purpose, string semanticHash)
    {
        // 内容ハッシュは内容だけの同一性。判断の公開単位には判断要求を含め、同じ内容の次の要求を混ぜない。
        if (purpose == "decision")
            return state.IntakeId + "\n" + purpose + "\n" + (state.DecisionRequestId ?? "") + "\n" + semanticHash;
        return state.IntakeId + "\n" + purpose + "\n" + semanticHash;
    }

    private static string ContextRevision(IntakeState state)
    {
        var material = string.Join('\n', state.ReadSet.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value));
        if (!string.IsNullOrWhiteSpace(state.PolicySnapshotHash)) material += "\npolicy=" + state.PolicySnapshotHash;
        return Hashing.Sha256(material);
    }

    private Publisher Publisher() => new(catalog, dataRoot, remote, branch, BeforePush);

    private void Save(IntakeState state)
    {
        var path = Path.Combine(dataRoot, "intakes", state.IntakeId + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonHelp.Write(state.ToJson()), Utf8);
        File.Move(temp, path, true);
    }

    private async Task<IntakeState?> TryLoadAsync(string intakeId)
    {
        var path = Path.Combine(dataRoot, "intakes", intakeId + ".json");
        if (File.Exists(path)) return IntakeState.FromJson(JsonHelp.ParseObject(await File.ReadAllTextAsync(path, Utf8)));
        try
        {
            var text = await Publisher().ReadOriginTextAsync("runtime/records/intakes/" + intakeId + ".json");
            var state = IntakeState.FromJson(JsonHelp.ParseObject(text));
            foreach (var transaction in state.Transactions)
            {
                if (transaction.State == "committed") transaction.State = "published";
            }
            Save(state);
            return state;
        }
        catch (RuntimeFailure ex) when (ex.Code == "read_failed")
        {
            return null;
        }
    }

    private async Task<IntakeState> LoadRequiredAsync(string intakeId) =>
        await TryLoadAsync(intakeId) ?? throw new RuntimeFailure("unknown_intake", "Intake was not preserved: " + intakeId);

    private async Task<string> FindIntakeForOperationAsync(string operationId)
    {
        var directory = Path.Combine(dataRoot, "intakes");
        if (Directory.Exists(directory))
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
            {
                var state = IntakeState.FromJson(JsonHelp.ParseObject(File.ReadAllText(file, Utf8)));
                if (state.Operations.Any(item => item.OperationId == operationId)) return state.IntakeId;
            }
        }
        foreach (var path in await Publisher().ListOriginPathsAsync("runtime/records/intakes"))
        {
            if (!path.EndsWith(".json", StringComparison.Ordinal)) continue;
            var intakeId = Path.GetFileNameWithoutExtension(path);
            if (await TryLoadAsync(intakeId) is IntakeState state && state.Operations.Any(item => item.OperationId == operationId))
                return state.IntakeId;
        }
        throw new RuntimeFailure("unknown_operation", "Operation was not preserved: " + operationId);
    }

    private static void RequireRuntimeId(string value, string prefix)
    {
        if (value.Length != prefix.Length + 16 || !value.StartsWith(prefix, StringComparison.Ordinal))
            throw new RuntimeFailure("invalid_id", "Unsupported id.");
        foreach (var item in value.AsSpan(prefix.Length))
        {
            if ((item < '0' || item > '9') && (item < 'a' || item > 'f'))
                throw new RuntimeFailure("invalid_id", "Unsupported id.");
        }
    }

    private static JsonObject Blocked(IntakeState? state, string code, string resume) => new()
    {
        ["kind"] = "blocked",
        ["intake_id"] = state?.IntakeId,
        ["code"] = code,
        ["decision_request_id"] = state?.DecisionRequestId,
        ["context_revision"] = state?.ContextRevision,
        ["operation_id"] = state?.HandedOffOperationId,
        ["transaction_id"] = state?.Transactions.LastOrDefault()?.TransactionId,
        ["resume"] = resume
    };

    private static JsonObject Finished(IntakeState state, string reason) => new()
    {
        ["kind"] = "finished",
        ["intake_id"] = state.IntakeId,
        ["reason"] = reason
    };

    private static string ResourceText(string text)
    {
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        return text.EndsWith('\n') ? text : text + "\n";
    }

    private Dictionary<string, string> MapHashes(Dictionary<string, string> hashes)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in hashes) map[catalog.GetResource(pair.Key).RelativePath] = pair.Value;
        return map;
    }

    private static void RequireToken(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(item => !(char.IsAsciiLetterOrDigit(item) || item is '.' or '_' or '-')))
            throw new RuntimeFailure("invalid_token", name + " has unsupported characters.");
    }

    private static Dictionary<string, string> ReadWrites(string path) => ReadMap(JsonHelp.ParseObject(File.ReadAllText(path, Utf8)));

    private static Dictionary<string, string> ReadMap(JsonObject json)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in json) map[pair.Key] = pair.Value!.GetValue<string>();
        return map;
    }

    private static void WriteMap(string path, Dictionary<string, string> writes)
    {
        var json = new JsonObject();
        foreach (var pair in writes.OrderBy(pair => pair.Key, StringComparer.Ordinal)) json[pair.Key] = pair.Value;
        File.WriteAllText(path, JsonHelp.Write(json), Utf8);
    }

    private static JsonObject Map(IReadOnlyDictionary<string, string> values)
    {
        var json = new JsonObject();
        foreach (var pair in values.OrderBy(pair => pair.Key, StringComparer.Ordinal)) json[pair.Key] = pair.Value;
        return json;
    }
}
