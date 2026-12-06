using System.Text.Json.Nodes;

namespace BotRuntime;

sealed class IntakeState
{
    public string IntakeId { get; set; } = "";
    public string NamespaceName { get; set; } = "";
    public string EnvironmentName { get; set; } = "";
    public string BotId { get; set; } = "";
    public string Scope { get; set; } = "";
    public string InputKind { get; set; } = "";
    public string SourceRef { get; set; } = "";
    public string Text { get; set; } = "";
    public string TextHash { get; set; } = "";
    public string Trigger { get; set; } = "";
    public string Progress { get; set; } = "preserved";
    public string? BlockCode { get; set; }
    public string? DecisionRequestId { get; set; }
    public string? ContextRevision { get; set; }
    public string? DecisionHash { get; set; }
    public string? DecisionRawHash { get; set; }
    public string? PolicySnapshotHash { get; set; }
    public string? Continuation { get; set; }
    public int NextIndex { get; set; }
    public string? HandedOffOperationId { get; set; }
    public string? UnconfirmedReplyOperationId { get; set; }
    public Dictionary<string, string> ReadSet { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> ExpectedHashes { get; } = new(StringComparer.Ordinal);
    public List<string> EvidenceRefs { get; } = [];
    public int Generation { get; set; } = 1;
    public List<OperationState> Operations { get; } = [];
    public List<TransactionState> Transactions { get; } = [];
    public List<DeliveryNote> DeliveryNotes { get; } = [];

    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["schema"] = 1,
            ["intake_id"] = IntakeId,
            ["namespace"] = NamespaceName,
            ["environment"] = EnvironmentName,
            ["bot_id"] = BotId,
            ["scope"] = Scope,
            ["input_kind"] = InputKind,
            ["source_ref"] = SourceRef,
            ["text"] = Text,
            ["text_hash"] = TextHash,
            ["trigger"] = Trigger,
            ["progress"] = Progress,
            ["block_code"] = BlockCode is null ? null : JsonValue.Create(BlockCode),
            ["decision_request_id"] = DecisionRequestId is null ? null : JsonValue.Create(DecisionRequestId),
            ["context_revision"] = ContextRevision is null ? null : JsonValue.Create(ContextRevision),
            ["decision_hash"] = DecisionHash is null ? null : JsonValue.Create(DecisionHash),
            ["decision_raw_hash"] = DecisionRawHash is null ? null : JsonValue.Create(DecisionRawHash),
            ["policy_snapshot_hash"] = PolicySnapshotHash is null ? null : JsonValue.Create(PolicySnapshotHash),
            ["continuation"] = Continuation is null ? null : JsonValue.Create(Continuation),
            ["next_index"] = NextIndex,
            ["handed_off_operation_id"] = HandedOffOperationId is null ? null : JsonValue.Create(HandedOffOperationId),
            ["unconfirmed_reply_operation_id"] = UnconfirmedReplyOperationId is null ? null : JsonValue.Create(UnconfirmedReplyOperationId),
            ["generation"] = Generation,
            ["read_set"] = Map(ReadSet),
            ["expected_hashes"] = Map(ExpectedHashes),
            ["evidence_refs"] = new JsonArray(EvidenceRefs.Select(item => (JsonNode)item).ToArray()),
            ["operations"] = new JsonArray(Operations.Select(item => item.ToJson()).ToArray()),
            ["transactions"] = new JsonArray(Transactions.Select(item => item.ToJson()).ToArray()),
            ["delivery_notes"] = new JsonArray(DeliveryNotes.Select(item => item.ToJson()).ToArray())
        };
        return json;
    }

    public static IntakeState FromJson(JsonObject json)
    {
        var state = new IntakeState
        {
            IntakeId = JsonHelp.RequiredString(json, "intake_id"),
            NamespaceName = JsonHelp.RequiredString(json, "namespace"),
            EnvironmentName = JsonHelp.RequiredString(json, "environment"),
            BotId = JsonHelp.RequiredString(json, "bot_id"),
            Scope = JsonHelp.RequiredString(json, "scope"),
            InputKind = JsonHelp.RequiredString(json, "input_kind"),
            SourceRef = JsonHelp.OptionalString(json, "source_ref") ?? "",
            Text = JsonHelp.OptionalString(json, "text") ?? "",
            TextHash = JsonHelp.RequiredString(json, "text_hash"),
            Trigger = JsonHelp.OptionalString(json, "trigger") ?? "",
            Progress = JsonHelp.RequiredString(json, "progress"),
            BlockCode = JsonHelp.OptionalString(json, "block_code"),
            DecisionRequestId = JsonHelp.OptionalString(json, "decision_request_id"),
            ContextRevision = JsonHelp.OptionalString(json, "context_revision"),
            DecisionHash = JsonHelp.OptionalString(json, "decision_hash"),
            DecisionRawHash = JsonHelp.OptionalString(json, "decision_raw_hash"),
            PolicySnapshotHash = JsonHelp.OptionalString(json, "policy_snapshot_hash"),
            Continuation = JsonHelp.OptionalString(json, "continuation"),
            NextIndex = json["next_index"]?.GetValue<int>() ?? 0,
            HandedOffOperationId = JsonHelp.OptionalString(json, "handed_off_operation_id"),
            UnconfirmedReplyOperationId = JsonHelp.OptionalString(json, "unconfirmed_reply_operation_id"),
            Generation = json["generation"]?.GetValue<int>() ?? 1
        };
        CopyMap(JsonHelp.RequiredObject(json, "read_set"), state.ReadSet);
        CopyMap(JsonHelp.RequiredObject(json, "expected_hashes"), state.ExpectedHashes);
        foreach (var node in JsonHelp.RequiredArray(json, "evidence_refs")) state.EvidenceRefs.Add(node!.GetValue<string>());
        foreach (var node in JsonHelp.RequiredArray(json, "operations")) state.Operations.Add(OperationState.FromJson((JsonObject)node!));
        foreach (var node in JsonHelp.RequiredArray(json, "transactions")) state.Transactions.Add(TransactionState.FromJson((JsonObject)node!));
        foreach (var node in JsonHelp.RequiredArray(json, "delivery_notes")) state.DeliveryNotes.Add(DeliveryNote.FromJson((JsonObject)node!));
        return state;
    }

    private static JsonObject Map(Dictionary<string, string> values)
    {
        var json = new JsonObject();
        foreach (var pair in values.OrderBy(pair => pair.Key, StringComparer.Ordinal)) json[pair.Key] = pair.Value;
        return json;
    }

    private static void CopyMap(JsonObject json, Dictionary<string, string> target)
    {
        foreach (var pair in json)
        {
            if (pair.Value is null) continue;
            target[pair.Key] = pair.Value.GetValue<string>();
        }
    }
}

sealed class OperationState
{
    public string OperationId { get; set; } = "";
    public string LocalKey { get; set; } = "";
    public string CapabilityId { get; set; } = "";
    public string Origin { get; set; } = "model";
    public JsonObject Arguments { get; set; } = new();
    public string ContentHash { get; set; } = "";
    public string State { get; set; } = "planned";
    public string? ResultStatus { get; set; }
    public string? ResultHash { get; set; }
    public string? ResultBody { get; set; }
    public string? ResultRawHash { get; set; }

    public JsonObject ToJson() => new()
    {
        ["operation_id"] = OperationId,
        ["local_key"] = LocalKey,
        ["capability_id"] = CapabilityId,
        ["origin"] = Origin,
        ["arguments"] = JsonHelp.CloneObject(Arguments),
        ["content_hash"] = ContentHash,
        ["state"] = State,
        ["result_status"] = ResultStatus is null ? null : JsonValue.Create(ResultStatus),
        ["result_hash"] = ResultHash is null ? null : JsonValue.Create(ResultHash),
        ["result_body"] = ResultBody is null ? null : JsonValue.Create(ResultBody),
        ["result_raw_hash"] = ResultRawHash is null ? null : JsonValue.Create(ResultRawHash)
    };

    public static OperationState FromJson(JsonObject json) => new()
    {
        OperationId = JsonHelp.RequiredString(json, "operation_id"),
        LocalKey = JsonHelp.RequiredString(json, "local_key"),
        CapabilityId = JsonHelp.RequiredString(json, "capability_id"),
        Origin = JsonHelp.RequiredString(json, "origin"),
        Arguments = JsonHelp.RequiredObject(json, "arguments"),
        ContentHash = JsonHelp.RequiredString(json, "content_hash"),
        State = JsonHelp.RequiredString(json, "state"),
        ResultStatus = JsonHelp.OptionalString(json, "result_status"),
        ResultHash = JsonHelp.OptionalString(json, "result_hash"),
        ResultBody = JsonHelp.OptionalString(json, "result_body"),
        ResultRawHash = JsonHelp.OptionalString(json, "result_raw_hash")
    };
}

sealed class TransactionState
{
    public string TransactionId { get; set; } = "";
    public string Purpose { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public string State { get; set; } = "local_durable";
    public string? LocalCommit { get; set; }
    public string? PublishedCommit { get; set; }
    public int RebaselineCount { get; set; }

    public JsonObject ToJson() => new()
    {
        ["transaction_id"] = TransactionId,
        ["purpose"] = Purpose,
        ["content_hash"] = ContentHash,
        ["state"] = State,
        ["local_commit"] = LocalCommit is null ? null : JsonValue.Create(LocalCommit),
        ["published_commit"] = PublishedCommit is null ? null : JsonValue.Create(PublishedCommit),
        ["rebaseline_count"] = RebaselineCount
    };

    public static TransactionState FromJson(JsonObject json) => new()
    {
        TransactionId = JsonHelp.RequiredString(json, "transaction_id"),
        Purpose = JsonHelp.RequiredString(json, "purpose"),
        ContentHash = JsonHelp.RequiredString(json, "content_hash"),
        State = JsonHelp.RequiredString(json, "state"),
        LocalCommit = JsonHelp.OptionalString(json, "local_commit"),
        PublishedCommit = JsonHelp.OptionalString(json, "published_commit"),
        RebaselineCount = json["rebaseline_count"]?.GetValue<int>() ?? 0
    };
}

sealed class DeliveryNote
{
    public string OperationId { get; set; } = "";
    public string BodySha256 { get; set; } = "";
    public string Statement { get; set; } = "";

    public JsonObject ToJson() => new()
    {
        ["operation_id"] = OperationId,
        ["body_sha256"] = BodySha256,
        ["statement"] = Statement
    };

    public static DeliveryNote FromJson(JsonObject json) => new()
    {
        OperationId = JsonHelp.RequiredString(json, "operation_id"),
        BodySha256 = JsonHelp.RequiredString(json, "body_sha256"),
        Statement = JsonHelp.RequiredString(json, "statement")
    };
}
