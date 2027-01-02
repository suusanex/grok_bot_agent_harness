using System.Text;
using System.Text.Json.Nodes;

namespace BotRuntime;

// 隔離したGitと偽の判断だけで、共通Runtimeと外部カタログの契約を確認する。実Botと実モデルは使わない。
static class RuntimeSelfTest
{
    private static readonly UTF8Encoding Utf8 = new(false);

    public static async Task RunAsync()
    {
        await TestIdentityAndConflictAsync();
        await TestDecisionLifecycleAsync();
        await TestImpressionAndPartialMemoryAsync();
        await TestBoundariesAsync();
        await TestViewAndFetchAsync();
        await TestResultEdgesAsync();
        await TestPublicationEdgesAsync();
        await TestLocksAndWorktreesAsync();
        await TestFreshRootAsync();
        await TestFollowUpJudgmentAsync();
        await TestResultSurvivesPremiseChangeAsync();
        await TestDeliveryRetryAsync();
        await TestDecisionRequestSeparatesPublicationAsync();
        await TestRecoverKeepsNewerResultAsync();
        await TestCurrentResultFailureResumesAsync();
        await TestNextHandoffStopsWhenPremiseChangesAsync();
        await TestUninspectedWriteStopsAsync();
        await TestPolicySnapshotStopsNextHandoffAsync();
        await TestAgentOutputIsNotRepairedAsync();
        await TestOwnMemoryUpdateAllowsNextHandoffAsync();
        await TestRecoverKeepsResultMismatchAsync();
        await TestCatalogLoadAndResolutionAsync();
        await TestSubmoduleGitlinkCompatibilityAsync();
        await TestRemediatedBoundariesAsync();
        await TestDecisionPromptStatesRequiredFieldsAsync();
    }

    private static async Task TestIdentityAndConflictAsync()
    {
        await using var fx = await Fixture.CreateAsync("v01");
        var first = await fx.AcceptAsync("task-advisor", "production", "room", "same text", "src-1");
        var again = await fx.AcceptAsync("task-advisor", "production", "room", "same text", "src-1");
        Expect(Kind(first) == "blocked" && Code(first) == "decision_required", "first accept did not ask for a decision");
        Expect(Str(first, "intake_id") == Str(again, "intake_id"), "same source and text changed the intake id");
        var otherBot = await fx.AcceptAsync("digest-advisor", "production", "room", "same text", "src-1");
        var otherEnv = await fx.AcceptAsync("task-advisor", "evaluation", "room", "same text", "src-1");
        var otherScope = await fx.AcceptAsync("task-advisor", "production", "other-room", "same text", "src-1");
        Expect(Distinct(Str(first, "intake_id"), Str(otherBot, "intake_id"), Str(otherEnv, "intake_id"), Str(otherScope, "intake_id")), "bot, environment, or scope reused an intake");
        var conflict = await fx.AcceptAsync("task-advisor", "production", "room", "different text", "src-1");
        Expect(Code(conflict) == "source_conflict", "different text was merged into the same intake");
        Expect(File.Exists(Path.Combine(fx.DataRoot, "evidence", Hashing.Sha256("different text") + ".txt")), "conflicting text was not preserved");
        var saved = await File.ReadAllTextAsync(Path.Combine(fx.DataRoot, "intakes", Str(first, "intake_id") + ".json"), Utf8);
        Expect(saved.Contains(Hashing.Sha256("same text"), StringComparison.Ordinal), "original intake text was replaced");
        var original = "same line\r\n";
        var crlf = await fx.AcceptAsync("task-advisor", "production", "room", original, "crlf-1");
        var preserved = await File.ReadAllTextAsync(Path.Combine(fx.DataRoot, "evidence", Hashing.Sha256(original) + ".txt"), Utf8);
        Expect(preserved == original && fx.Load(Str(crlf, "intake_id")).Text == original, "intake text was normalized before preservation");
        var lf = await fx.AcceptAsync("task-advisor", "production", "room", "same line\n", "crlf-1");
        Expect(Code(lf) == "source_conflict", "normalized text replaced the original intake");
        var escaped = await ThrowsAsync(() => fx.Host.ResumeAsync("../escape"));
        Expect(escaped.Code == "invalid_id", "path-like intake id was accepted");
        Expect(!File.Exists(Path.Combine(Directory.GetParent(fx.Root)!.FullName, "escape")), "invalid id wrote outside the data root");
    }

    private static async Task TestDecisionLifecycleAsync()
    {
        await using var fx = await Fixture.CreateAsync("life");
        var before = await fx.CommitCountAsync();
        var accepted = await fx.AcceptAsync("x-post-watcher", "production", "thread", "hello", "life-1");
        var decision = Decision(accepted, "complete", [], ("fetch", "x-fetch", XFetchArgs()));
        var handed = await fx.Host.SubmitDecisionAsync(Str(accepted, "intake_id"), decision);
        Expect(Kind(handed) == "execute_operation", "published decision did not hand off one operation");
        Expect(Str(handed, "capability_id") == "x-fetch", "handed capability changed");
        var operationId = Str(handed, "operation_id");
        var after = await fx.CommitCountAsync();
        var resumed = await fx.Host.ResumeAsync(Str(accepted, "intake_id"));
        Expect(Kind(resumed) == "blocked" && Code(resumed) == "handoff_unconfirmed", "resume replayed an executed handoff");
        Expect(resumed["arguments"] is null && resumed["body"] is null, "unconfirmed handoff included execution arguments");
        var retried = await fx.Host.SubmitDecisionAsync(Str(accepted, "intake_id"), decision);
        Expect(Kind(retried) != "execute_operation", "same decision minted another handoff");
        Expect(await fx.CommitCountAsync() == after, "same decision published again");
        var state = fx.Load(Str(accepted, "intake_id"));
        Expect(state.Operations.Count == 1 && state.Operations[0].OperationId == operationId, "same decision created another operation id");
        var changed = Decision(accepted, "complete", [], ("other", "x-fetch", XFetchArgs()));
        var conflict = await fx.Host.SubmitDecisionAsync(Str(accepted, "intake_id"), changed);
        Expect(Code(conflict) == "decision_conflict", "different decision output was accepted");
        Expect(fx.Load(Str(accepted, "intake_id")).Operations.Count == 1, "conflicting decision added an operation");
        Expect(await fx.CommitCountAsync() == after && after == before + 1, "decision publication count drifted");
        var rawHash = Hashing.Sha256(decision);
        Expect(File.Exists(Path.Combine(fx.DataRoot, "decisions", rawHash + ".json")), "decision raw json was not preserved");
        Expect((await fx.ShowAsync("runtime/evidence/decisions/" + rawHash + ".json")).Contains("fixture", StringComparison.Ordinal), "adopted decision raw json was not published");

        var ordered = await fx.AcceptAsync("x-post-watcher", "production", "thread", "order", "order-1");
        var forward = Decision(ordered, "complete", [], ("one", "x-fetch", XFetchArgs("1")), ("two", "x-fetch", XFetchArgs("2")));
        var reverse = Decision(ordered, "complete", [], ("two", "x-fetch", XFetchArgs("2")), ("one", "x-fetch", XFetchArgs("1")));
        var handedOrder = await fx.Host.SubmitDecisionAsync(Str(ordered, "intake_id"), forward);
        Expect(Kind(handedOrder) == "execute_operation" && Str(handedOrder, "capability_id") == "x-fetch", "ordered decision did not hand off the first operation");
        var reversed = await fx.Host.SubmitDecisionAsync(Str(ordered, "intake_id"), reverse);
        Expect(Code(reversed) == "decision_conflict", "reordered operations were treated as the same decision");
        Expect(fx.Load(Str(ordered, "intake_id")).Operations.Count == 2, "reordered decision replaced the operation plan");

        var reasoned = await fx.AcceptAsync("x-post-watcher", "production", "thread", "reason", "reason-1");
        var basis = Decision(reasoned, "complete", [], ("fetch", "x-fetch", XFetchArgs()));
        var altered = JsonHelp.ParseObject(basis);
        altered["reason"] = "別の根拠";
        var firstReason = await fx.Host.SubmitDecisionAsync(Str(reasoned, "intake_id"), basis);
        Expect(Kind(firstReason) == "execute_operation", "decision with a reason was not handed off");
        var otherReason = await fx.Host.SubmitDecisionAsync(Str(reasoned, "intake_id"), altered.ToJsonString());
        Expect(Code(otherReason) == "decision_conflict", "a different reason was treated as the same decision");
        Expect(File.Exists(Path.Combine(fx.DataRoot, "decisions", Hashing.Sha256(altered.ToJsonString()) + ".json")), "conflicting decision raw json was discarded");
    }

    private static async Task TestImpressionAndPartialMemoryAsync()
    {
        await using var fx = await Fixture.CreateAsync("memory");
        var taskBot = await fx.AcceptAsync("task-advisor", "production", "room", "partial", "task-1");
        var taskDecision = Decision(taskBot, "complete", [Update("task-progress", "回答済み: 済", "回答済み: 反映")]);
        var savedTask = await fx.Host.SubmitDecisionAsync(Str(taskBot, "intake_id"), taskDecision);
        Expect(Kind(savedTask) == "finished" && Str(savedTask, "reason") == "memory_saved", "task partial answer did not finish as memory only");
        var taskText = await fx.ShowAsync(fx.Catalog.GetResource("task-progress").RelativePath);
        Expect(taskText.Contains("回答済み: 反映", StringComparison.Ordinal) && taskText.Contains("未回答: 未回答印", StringComparison.Ordinal), "partial answer changed an untouched line");
        var resumed = await fx.Host.ResumeAsync(Str(taskBot, "intake_id"));
        Expect(Kind(resumed) == "finished", "memory-only intake asked for another decision");

        var digest = await fx.AcceptAsync("digest-advisor", "production", "thread", "impression", "digest-1");
        var impression = Decision(digest, "complete", [Update("shared-profile", "関心: 安定", "関心: 印象")]);
        var savedDigest = await fx.Host.SubmitDecisionAsync(Str(digest, "intake_id"), impression);
        Expect(Kind(savedDigest) == "finished" && Str(savedDigest, "reason") == "memory_saved", "impression-only decision continued");
        Expect((await fx.ShowAsync(fx.Catalog.GetResource("shared-profile").RelativePath)).Contains("関心: 印象", StringComparison.Ordinal), "impression was not published");
    }

    private static async Task TestBoundariesAsync()
    {
        await using var fx = await Fixture.CreateAsync("bound");
        var unknownCapDenied = await fx.AcceptAsync("digest-advisor", "production", "thread", "retired capability", "retired-1");
        var rejectedLegacy = await fx.Host.SubmitDecisionAsync(Str(unknownCapDenied, "intake_id"), Decision(unknownCapDenied, "complete", [], ("fetch", "news-fetch", new JsonObject())));
        Expect(Code(rejectedLegacy) == "capability_forbidden", "digest-advisor was allowed to invoke unregistered capability");
        var x = await fx.AcceptAsync("x-post-watcher", "production", "thread", "no append", "x-1");
        var append = Decision(x, "complete", [], ("save", "notion-append", new JsonObject()));
        var denied = await fx.Host.SubmitDecisionAsync(Str(x, "intake_id"), append);
        Expect(Code(denied) == "capability_forbidden", "x bot was allowed to save to append");
        var digest = await fx.AcceptAsync("digest-advisor", "production", "thread", "append args", "append-1");
        var missingBody = Decision(digest, "complete", [], ("save", "notion-append", new JsonObject()));
        var rejectedSave = await fx.Host.SubmitDecisionAsync(Str(digest, "intake_id"), missingBody);
        Expect(Code(rejectedSave) == "capability_forbidden", "append save without a body was handed off");
        var memory = Decision(x, "complete", [Update("task-progress", "回答済み: 済", "回答済み: 侵害")]);
        var forbidden = await fx.Host.SubmitDecisionAsync(Str(x, "intake_id"), memory);
        Expect(Code(forbidden) == "memory_forbidden", "x bot wrote task progress");
        Expect(!(await fx.ShowAsync(fx.Catalog.GetResource("task-progress").RelativePath)).Contains("侵害", StringComparison.Ordinal), "forbidden memory was published");

        var taskArgs = await fx.AcceptAsync("task-advisor", "production", "room", "notion args", "notion-args-1");
        Expect(Code(await fx.Host.SubmitDecisionAsync(Str(taskArgs, "intake_id"), Decision(taskArgs, "complete", [], ("fetch", "notion-fetch", new JsonObject())))) == "argument_required",
            "notion-fetch without target was handed off");
        foreach (var (tag, args) in new (string, JsonObject)[]
        {
            ("empty", new JsonObject()),
            ("bad-kind", new JsonObject { ["kind"] = "timeline", ["query"] = "Codex" }),
            ("search-no-query", new JsonObject { ["kind"] = "search" }),
            ("bookmarks-no-range", new JsonObject { ["kind"] = "bookmarks" }),
            ("likes-no-range", new JsonObject { ["kind"] = "likes" })
        })
        {
            var invalidX = await fx.AcceptAsync("x-post-watcher", "production", "thread", "x args " + tag, "x-args-" + tag);
            Expect(Code(await fx.Host.SubmitDecisionAsync(Str(invalidX, "intake_id"), Decision(invalidX, "complete", [], ("fetch", "x-fetch", args)))) == "argument_required",
                "invalid x-fetch accepted: " + tag);
        }
        foreach (var (tag, args) in new (string, JsonObject)[]
        {
            ("search", new JsonObject { ["kind"] = "search", ["query"] = "Codex" }),
            ("bookmarks", new JsonObject { ["kind"] = "bookmarks", ["range"] = "直近20件" }),
            ("likes", new JsonObject { ["kind"] = "likes", ["range"] = "過去3日" })
        })
        {
            var validX = await fx.AcceptAsync("x-post-watcher", "production", "thread", "valid x " + tag, "x-valid-" + tag);
            var handedValid = await fx.Host.SubmitDecisionAsync(Str(validX, "intake_id"), Decision(validX, "complete", [], ("fetch", "x-fetch", args)));
            Expect(Kind(handedValid) == "execute_operation" && Str(handedValid, "capability_id") == "x-fetch",
                "valid x-fetch rejected: " + tag);
        }
    }

    private static async Task TestViewAndFetchAsync()
    {
        await using var fx = await Fixture.CreateAsync("view");
        var before = await fx.CommitCountAsync();
        var view = await fx.Host.AcceptAsync(fx.Request("task-advisor", "production", "task-progress", "registered_view", "view text", "view-1", null));
        Expect(Kind(view) == "display_view" && Str(view, "body").Contains("未回答: 未回答印", StringComparison.Ordinal), "registered view did not show the published file");
        Expect(await fx.CommitCountAsync() == before, "registered view created a commit");
        var fetch = await fx.Host.AcceptAsync(fx.Request("x-post-watcher", "production", "route", "registered_fetch", """{"kind":"bookmarks","range":"直近20件"}""", "fetch-1", "x-fetch"));
        Expect(Kind(fetch) == "execute_operation" && Str(fetch, "origin") == "registered_route" && Str(fetch, "capability_id") == "x-fetch", "registered fetch did not stay mechanical");
        var emptyRegisteredFetch = await fx.Host.AcceptAsync(fx.Request("x-post-watcher", "production", "route", "registered_fetch", "fetch", "fetch-empty", "x-fetch"));
        Expect(Code(emptyRegisteredFetch) == "argument_required", "empty registered_fetch x-fetch was allowed");
        var retiredCapFetch = await fx.Host.AcceptAsync(fx.Request("digest-advisor", "production", "route", "registered_fetch", "fetch", "fetch-retired", "news-fetch"));
        Expect(Code(retiredCapFetch) == "capability_forbidden", "unregistered capability was allowed in registered_fetch");
        var native = await fx.Host.AcceptAsync(fx.Request("digest-advisor", "production", "route", "registered_fetch", "fetch", "fetch-2", "native-reply"));
        Expect(Code(native) == "capability_forbidden", "registered fetch handed off a native reply");
        var write = await fx.Host.AcceptAsync(fx.Request("digest-advisor", "production", "route", "registered_fetch", "save", "fetch-3", "notion-append"));
        Expect(Code(write) == "capability_forbidden" && Kind(write) != "execute_operation", "registered fetch handed off a write");
        var question = await fx.Host.AcceptAsync(fx.Request("task-advisor", "production", "route", "registered_fetch", "ask", "fetch-4", "notion-question"));
        Expect(Code(question) == "capability_forbidden", "registered fetch handed off a question write");
        var other = Path.Combine(fx.Root, "other.git");
        await GitProcess.RequiredAsync(fx.Root, "init", "--bare", "-b", "main", other);
        var mismatched = new RuntimeHost(fx.Catalog, fx.DataRoot, other, "main");
        var wrongRemote = await mismatched.AcceptAsync(fx.Request("task-advisor", "production", "task-progress", "registered_view", "other", "view-other", null));
        Expect(Code(wrongRemote) == "remote_mismatch", "a different remote reused the cached publication");
        await fx.PushFileAsync("bots/digest-advisor/state.md", "");
        var missing = await fx.Host.AcceptAsync(fx.Request("digest-advisor", "production", "digest-state", "registered_view", "missing", "view-2", null));
        Expect(Code(missing) == "read_failed", "missing registered view fell back to another body");
    }

    private static async Task TestResultEdgesAsync()
    {
        await using var fx = await Fixture.CreateAsync("result");
        var zero = await fx.DriveToExecuteAsync("x-post-watcher", "zero", "zero-1", ("fetch", "x-fetch", XFetchArgs()));
        var done = await fx.ResultAsync(zero.IntakeId, zero.Action, "succeeded", "[]");
        Expect(Kind(done) == "finished" && Str(done, "reason") == "completed", "zero items was treated as failure");
        Expect(fx.Load(zero.IntakeId).Operations[0].ResultStatus == "succeeded", "zero-item success was rewritten");
        var raw = ResultJson(zero.Action, "succeeded", "[]", fx.NamespaceName, "production");
        var rawText = await fx.ShowAsync("runtime/evidence/results/" + Str(zero.Action, "operation_id") + "/" + Hashing.Sha256(raw) + ".json");
        Expect(rawText.Contains("\"status\":\"succeeded\"", StringComparison.Ordinal) || rawText.Contains("\"status\": \"succeeded\"", StringComparison.Ordinal), "raw result was not published");
        var referenced = ResultJson(zero.Action, "succeeded", "[]", fx.NamespaceName, "production", "ref-2");
        var differentRef = await fx.Host.ReturnResultAsync(zero.IntakeId, Str(zero.Action, "operation_id"), referenced);
        Expect(Code(differentRef) == "result_conflict", "a different external reference was treated as the same result");

        var many = await fx.DriveToExecuteAsync("task-advisor", "chain", "chain-1",
            ("read", "notion-fetch", NotionFetchArgs("1")),
            ("read2", "notion-fetch", NotionFetchArgs("2")),
            ("reply", "native-reply", new JsonObject { ["body"] = "回答です" }));
        var first = await fx.ResultAsync(many.IntakeId, many.Action, "succeeded", "items=1");
        Expect(Kind(first) == "execute_operation" && Str(first, "capability_id") == "notion-fetch", "successful result did not hand off the next operation once");
        var commits = await fx.CommitCountAsync();
        var same = await fx.ResultAsync(many.IntakeId, many.Action, "succeeded", "items=1");
        Expect(Kind(same) != "execute_operation", "identical result handed off again");
        Expect(await fx.CommitCountAsync() == commits, "identical result added a success publication");
        var rawDir = Path.Combine(fx.DataRoot, "results", Str(many.Action, "operation_id"));
        var conflict = await fx.ResultAsync(many.IntakeId, many.Action, "succeeded", "items=2");
        Expect(Code(conflict) == "result_conflict", "different result was applied as success");
        Expect(Directory.GetFiles(rawDir).Length >= 2, "conflicting raw result was discarded");
        Expect(fx.Load(many.IntakeId).Operations[0].ResultStatus == "succeeded", "conflict rewrote the recorded success");

        var mismatch = await fx.DriveToExecuteAsync("x-post-watcher", "env", "env-1", ("fetch", "x-fetch", XFetchArgs("1")));
        var wrong = ResultJson(mismatch.Action, "succeeded", "ok", fx.NamespaceName, "evaluation");
        var rejected = await fx.Host.ReturnResultAsync(mismatch.IntakeId, Str(mismatch.Action, "operation_id"), wrong);
        Expect(Code(rejected) == "environment_mismatch", "mismatched environment was accepted");
        Expect(Directory.GetFiles(Path.Combine(fx.DataRoot, "results", Str(mismatch.Action, "operation_id"))).Length == 1, "mismatched raw result was not preserved");
        Expect(fx.Load(mismatch.IntakeId).Operations[0].ResultStatus is null, "mismatched result was marked succeeded");

        var stopped = await fx.DriveToExecuteAsync("task-advisor", "stop", "stop-1",
            ("read", "notion-fetch", NotionFetchArgs("1")),
            ("read2", "notion-fetch", NotionFetchArgs("2")));
        var next = await fx.ResultAsync(stopped.IntakeId, stopped.Action, "succeeded", "ok");
        var failed = await fx.ResultAsync(stopped.IntakeId, next, "failed", "down");
        Expect(Code(failed) == "decision_required", "read failure did not return to judgment");
        var stoppedState = fx.Load(stopped.IntakeId);
        Expect(stoppedState.Operations[0].ResultStatus == "succeeded" && stoppedState.Operations[1].ResultStatus == "failed", "earlier success was dropped");
        Expect(stoppedState.Operations.All(item => item.State != "handed_off"), "later operation was handed off after failure");
        var unavailable = await fx.DriveToExecuteAsync("task-advisor", "unavailable", "un-1",
            ("fetch", "notion-fetch", NotionFetchArgs()),
            ("ask", "notion-question", new JsonObject { ["target"] = "課題", ["question"] = "確認" }));
        var held = await fx.ResultAsync(unavailable.IntakeId, unavailable.Action, "unavailable", "");
        Expect(Code(held) == "decision_required", "unavailable read did not return to judgment");
        Expect(fx.Load(unavailable.IntakeId).Operations[1].State == "superseded", "stale write survived failed read");
        var role = Path.Combine(fx.Root, "rejudge-role.md");
        File.WriteAllText(role, "role");
        var alternative = await AgentAdapter.JudgeAsync(fx.Host, fx.DataRoot, unavailable.IntakeId, null, role, work =>
        {
            var evidence = File.ReadAllText(Path.Combine(work, "results.md"));
            Expect(evidence.Contains("capability_id: notion-fetch") && evidence.Contains("status: unavailable") &&
                evidence.Contains("arguments: " + NotionFetchArgs().ToJsonString()), "missing failed read context");
            var bound = JsonHelp.ParseObject(File.ReadAllText(Path.Combine(work, "request.json")));
            File.WriteAllText(Path.Combine(work, "decision.json"), Decision(bound, "complete", []));
            return Task.FromResult(new AgentRun(0, "", "", false));
        });
        Expect(alternative["kind"]?.ToString() == "finished", "alternative evidence could not finish the task");
        var unknown = await fx.DriveToExecuteAsync("x-post-watcher", "unknown", "unk-1",
            ("fetch", "x-fetch", XFetchArgs()),
            ("reply", "native-reply", new JsonObject { ["body"] = "見送り" }));
        var unknownResult = await fx.ResultAsync(unknown.IntakeId, unknown.Action, "unknown", "");
        Expect(Code(unknownResult) == "decision_required", "unknown read dispatched a stale reply");
    }

    private static async Task TestPublicationEdgesAsync()
    {
        await using var replyFx = await Fixture.CreateAsync("reply");
        var presented = await replyFx.DriveToExecuteAsync("digest-advisor", "reply", "reply-1", ("reply", "native-reply", new JsonObject { ["body"] = "一度だけ" }));
        Expect(Kind(presented.Action) == "present_native_reply" && Str(presented.Action, "body") == "一度だけ", "native reply was not presented once");
        var quiet = await replyFx.Host.ResumeAsync(presented.IntakeId);
        Expect(Kind(quiet) == "finished" && Str(quiet, "reason") == "reply_unconfirmed" && quiet["body"] is null, "resume presented the reply again");
        var newer = await replyFx.AcceptAsync("digest-advisor", "production", "thread", "next", "reply-2");
        Expect(Code(newer) == "decision_required", "unconfirmed reply blocked a new intake");
        var bodyHash = Hashing.Sha256("一度だけ");
        var evidence = new JsonObject { ["operation_id"] = Str(presented.Action, "operation_id"), ["body_sha256"] = bodyHash, ["statement"] = "shown" }.ToJsonString();
        var recorded = await replyFx.Host.RecordDeliveryAsync(Str(presented.Action, "operation_id"), evidence);
        Expect(Kind(recorded) == "finished" && Str(recorded, "reason") == "delivery_recorded", "delivery evidence was rejected");
        Expect(replyFx.Load(presented.IntakeId).Operations.Count(item => item.CapabilityId == "native-reply") == 1, "delivery minted another reply");
        var again = await replyFx.Host.RecordDeliveryAsync(Str(presented.Action, "operation_id"), evidence);
        Expect(Str(again, "reason") == "delivery_already_recorded", "same delivery evidence was published as a new reply");
        Expect(Kind(await replyFx.Host.ResumeAsync(presented.IntakeId)) != "present_native_reply", "recorded reply was presented again");
        var freshDelivery = new RuntimeHost(replyFx.Catalog, Path.Combine(replyFx.Root, "fresh-delivery"), replyFx.Remote, "main");
        var fromGit = await freshDelivery.RecordDeliveryAsync(Str(presented.Action, "operation_id"), evidence);
        Expect(Str(fromGit, "reason") == "delivery_already_recorded", "fresh data root could not resolve the published reply");

        await TestHookOnceAsync();
        await TestRebaselineAsync();
        await TestRebaselineLimitAsync();
        await TestPremiseAsync();
        await TestUnpublishedHistoryAsync();
        await TestLostPushResponseAsync();
    }

    private static async Task TestHookOnceAsync()
    {
        await using var fx = await Fixture.CreateAsync("v05");
        fx.InstallFailOnceHook();
        var accepted = await fx.AcceptAsync("x-post-watcher", "production", "thread", "hook decision", "hook-d");
        await File.WriteAllTextAsync(Path.Combine(fx.Remote, "fail-once"), "1", Utf8);
        var blocked = await fx.Host.SubmitDecisionAsync(Str(accepted, "intake_id"), Decision(accepted, "complete", [], ("fetch", "x-fetch", XFetchArgs())));
        Expect(Kind(blocked) == "blocked" && Code(blocked) == "publication_blocked", "decision push was not stopped by the pre-receive hook");
        var planned = fx.Load(Str(accepted, "intake_id")).Operations[0];
        var early = new JsonObject { ["operation_id"] = planned.OperationId, ["capability_id"] = planned.CapabilityId, ["arguments"] = JsonHelp.CloneObject(planned.Arguments) };
        var tooSoon = await fx.Host.ReturnResultAsync(Str(accepted, "intake_id"), planned.OperationId, ResultJson(early, "succeeded", "early", fx.NamespaceName, "production"));
        Expect(Code(tooSoon) == "result_not_handed_off", "a result was applied before handoff");
        var recovered = await fx.Host.RecoverPublicationAsync(fx.Load(Str(accepted, "intake_id")).Transactions[^1].TransactionId);
        Expect(Code(recovered) == "publication_recovered" && Kind(recovered) != "execute_operation", "decision recovery reissued the operation");
        var resumed = await fx.Host.ResumeAsync(Str(accepted, "intake_id"));
        Expect(Code(resumed) == "handoff_unconfirmed" && Str(resumed, "operation_id") == planned.OperationId, "current decision failure did not resume as an unconfirmed handoff");

        var driven = await fx.DriveToExecuteAsync("x-post-watcher", "hook result", "hook-r", ("fetch", "x-fetch", XFetchArgs()));
        await File.WriteAllTextAsync(Path.Combine(fx.Remote, "fail-once"), "1", Utf8);
        var result = ResultJson(driven.Action, "succeeded", "external-ok", fx.NamespaceName, "production");
        var failed = await fx.Host.ReturnResultAsync(driven.IntakeId, Str(driven.Action, "operation_id"), result);
        Expect(Code(failed) == "publication_blocked", "result push failure was treated as success");
        Expect(File.Exists(Path.Combine(fx.DataRoot, "results", Str(driven.Action, "operation_id"), Hashing.Sha256(result) + ".json")), "raw result was not preserved");
        var before = await fx.CommitCountAsync();
        var transactionId = TransactionId(fx, driven.IntakeId, "result-" + Str(driven.Action, "operation_id"));
        var again = await fx.Host.RecoverPublicationAsync(transactionId);
        Expect(Code(again) == "publication_recovered" && Kind(again) != "execute_operation", "result recovery reexecuted the external operation");
        var after = await fx.CommitCountAsync();
        Expect(after == before + 1, "recovery did not publish the preserved result");
        var adopted = await fx.Host.RecoverPublicationAsync(transactionId);
        Expect(Code(adopted) == "publication_recovered" && await fx.CommitCountAsync() == after, "adopting a published result added another commit");
        Expect((await fx.ShowAsync("runtime/publications/" + transactionId + ".json")).Contains(transactionId, StringComparison.Ordinal), "published result transaction is missing");
    }

    private static async Task TestRebaselineAsync()
    {
        await using var fx = await Fixture.CreateAsync("v06");
        string? unrelated = null;
        fx.Host.BeforePush = async () => unrelated = await fx.PushFileAsync("notes/unrelated.txt", "other bot\n");
        var driven = await fx.DriveToExecuteAsync("x-post-watcher", "rebaseline", "reb-1", ("profile", "shared-profile", "関心: 安定", "関心: 回復後"), ("fetch", "x-fetch", XFetchArgs("one")));
        Expect(Kind(driven.Action) == "execute_operation", "single rebaseline did not finish the original handoff");
        Expect(unrelated is not null, "unrelated publication did not happen");
        var head = await GitProcess.RequiredAsync(fx.Remote, "rev-parse", "main");
        var parent = await GitProcess.RequiredAsync(fx.Remote, "rev-parse", "main^");
        Expect(parent == unrelated, "rebaseline overwrote the unrelated commit");
        var transactionId = fx.Load(driven.IntakeId).Transactions[^1].TransactionId;
        var recovered = await GitProcess.RequiredAsync(Path.Combine(fx.DataRoot, "cache"), "for-each-ref", "--format=%(objectname)", "refs/bot-runtime/recovery-commits/" + transactionId);
        Expect(recovered.Length > 0 && recovered != head, "recovery ref did not keep the original commit");
        Expect((await fx.ShowAsync("notes/unrelated.txt")).Contains("other bot", StringComparison.Ordinal), "unrelated file disappeared");
        Expect((await fx.ShowAsync(fx.Catalog.GetResource("shared-profile").RelativePath)).Contains("関心: 回復後", StringComparison.Ordinal), "memory update was lost during rebaseline");
        var replay = await fx.Host.ResumeAsync(driven.IntakeId);
        Expect(Code(replay) == "handoff_unconfirmed", "rebaseline repeated the external operation");
    }

    private static async Task TestRebaselineLimitAsync()
    {
        await using var fx = await Fixture.CreateAsync("limit");
        var accepted = await fx.AcceptAsync("x-post-watcher", "production", "thread", "limit", "limit-1");
        var decision = Decision(accepted, "complete", [], ("fetch", "x-fetch", XFetchArgs()));
        var transactionId = "tx_" + Hashing.Short(Str(accepted, "intake_id") + "\ndecision\n" + Str(accepted, "decision_request_id") + "\n" + DecisionInspect.Hash(JsonHelp.ParseObject(decision)));
        var path = Path.Combine(fx.DataRoot, "transactions", transactionId, "rebaseline.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "1", Utf8);
        fx.Host.BeforePush = async () =>
        {
            await fx.PushFileAsync("notes/limit.txt", "kept\n");
            fx.InstallFailOnceHook();
            File.WriteAllText(Path.Combine(fx.Remote, "fail-once"), "");
        };
        var blocked = await fx.Host.SubmitDecisionAsync(Str(accepted, "intake_id"), decision);
        Expect(Code(blocked) == "publication_blocked", "second push should have failed");
        fx.Host.BeforePush = null;
        await fx.PushFileAsync("notes/later.txt", "more work\n");
        var recovered = await fx.Host.RecoverPublicationAsync(transactionId);
        Expect(Kind(recovered) != "execute_operation", "recovery handed off an operation");
        Expect((await GitProcess.RunAsync(fx.Remote, "cat-file", "-e", "main:runtime/publications/" + transactionId + ".json")).Code == 0,
            "explicit publication did not recover after a second upstream push");
        Expect((await fx.ShowAsync("notes/limit.txt")).Contains("kept", StringComparison.Ordinal), "limit handling removed the other commit");
    }

    private static async Task TestPremiseAsync()
    {
        await using var changed = await Fixture.CreateAsync("v07a");
        var accepted = await changed.AcceptAsync("x-post-watcher", "production", "thread", "premise", "pre-1");
        await changed.PushFileAsync(changed.Catalog.GetResource("shared-profile").RelativePath, "# profile\n関心: 変更\n");
        var blocked = await changed.Host.SubmitDecisionAsync(Str(accepted, "intake_id"), Decision(accepted, "complete", [], ("fetch", "x-fetch", XFetchArgs())));
        Expect(Code(blocked) == "premise_changed" && Kind(blocked) != "execute_operation", "read set change still handed off: " + blocked.ToJsonString());

        await using var raced = await Fixture.CreateAsync("v07b");
        raced.Host.BeforePush = async () => await raced.PushFileAsync(raced.Catalog.GetResource("shared-profile").RelativePath, "# profile\n関心: 競合\n");
        var started = await raced.AcceptAsync("x-post-watcher", "production", "thread", "race", "pre-2");
        var failed = await raced.Host.SubmitDecisionAsync(Str(started, "intake_id"), Decision(started, "complete", [], ("fetch", "x-fetch", XFetchArgs())));
        Expect(Code(failed) == "premise_changed", "post-commit premise change was ignored");
        var transactionId = raced.Load(Str(started, "intake_id")).Transactions[^1].TransactionId;
        raced.Host.BeforePush = null;
        var recovered = await ThrowsAsync(() => raced.Host.RecoverPublicationAsync(transactionId));
        Expect(recovered.Code == "premise_changed", "recovery pushed a stale premise");
        var remote = await GitProcess.RunAsync(raced.Remote, "cat-file", "-e", "main:runtime/publications/" + transactionId + ".json");
        Expect(remote.Code != 0, "stale transaction reached the remote");
    }

    private static async Task TestUnpublishedHistoryAsync()
    {
        await using var fx = await Fixture.CreateAsync("v08");
        var accepted = await fx.AcceptAsync("x-post-watcher", "production", "thread", "dirty", "dirty-1");
        var intakeId = Str(accepted, "intake_id");
        var worktree = Path.Combine(fx.DataRoot, "worktrees", intakeId);
        await GitProcess.RequiredAsync(Path.Combine(fx.DataRoot, "cache"), "worktree", "add", "--detach", worktree, "origin/main");
        await File.WriteAllTextAsync(Path.Combine(worktree, "notes-local.txt"), "local only\n", Utf8);
        await GitProcess.RequiredAsync(worktree, "add", "--", "notes-local.txt");
        await GitProcess.RequiredAsync(worktree, "commit", "-m", "unrelated local");
        var before = await fx.CommitCountAsync();
        var blocked = await fx.Host.SubmitDecisionAsync(intakeId, Decision(accepted, "complete", [], ("fetch", "x-fetch", XFetchArgs())));
        Expect(Code(blocked) == "unpublished_history", "unrelated unpublished commit was published");
        Expect(await fx.CommitCountAsync() == before, "rejected publication changed the remote");
    }

    private static async Task TestLostPushResponseAsync()
    {
        await using var fx = await Fixture.CreateAsync("v15");
        var driven = await fx.DriveToExecuteAsync("x-post-watcher", "lost", "lost-1", ("fetch", "x-fetch", XFetchArgs()));
        var count = await fx.CommitCountAsync();
        var transactionId = fx.Load(driven.IntakeId).Transactions[^1].TransactionId;
        var recovered = await fx.Host.RecoverPublicationAsync(transactionId);
        Expect(Code(recovered) == "publication_recovered" && Kind(recovered) != "execute_operation", "lost response recovery reissued the operation");
        Expect(await fx.CommitCountAsync() == count, "adopting the remote transaction added a commit");
    }

    private static async Task TestLocksAndWorktreesAsync()
    {
        await using var fx = await Fixture.CreateAsync("lock");
        var accepted = await fx.AcceptAsync("x-post-watcher", "production", "thread", "locked", "lock-1");
        using (new ExclusiveLock(Path.Combine(fx.DataRoot, "locks", "publish.lock")))
        {
            var blocked = await fx.Host.SubmitDecisionAsync(Str(accepted, "intake_id"), Decision(accepted, "complete", [], ("fetch", "x-fetch", XFetchArgs())));
            Expect(Code(blocked) == "lock_held", "publish lock was stolen");
        }
        Expect(File.Exists(Path.Combine(fx.DataRoot, "evidence", Hashing.Sha256("locked") + ".txt")), "locked submit dropped preserved text");
        var key = string.Join('\n', fx.NamespaceName, "production", "x-post-watcher", "thread", "message", "lock-2");
        using (new ExclusiveLock(Path.Combine(fx.DataRoot, "locks", "source-" + Hashing.Short(key) + ".lock")))
        {
            var held = await ThrowsAsync(() => fx.AcceptAsync("x-post-watcher", "production", "thread", "locked source", "lock-2"));
            Expect(held.Code == "lock_held", "source lock was stolen");
        }
        Expect(File.Exists(Path.Combine(fx.DataRoot, "evidence", Hashing.Sha256("locked source") + ".txt")), "source lock dropped preserved text");

        var left = await fx.DriveToExecuteAsync("task-advisor", "left", "wt-1", ("fetch", "notion-fetch", NotionFetchArgs()));
        var right = await fx.DriveToExecuteAsync("x-post-watcher", "right", "wt-2", ("fetch", "x-fetch", XFetchArgs()));
        var leftIndex = await GitProcess.RequiredAsync(Path.Combine(fx.DataRoot, "worktrees", left.IntakeId), "rev-parse", "--git-path", "index");
        var rightIndex = await GitProcess.RequiredAsync(Path.Combine(fx.DataRoot, "worktrees", right.IntakeId), "rev-parse", "--git-path", "index");
        var leftHead = await GitProcess.RequiredAsync(Path.Combine(fx.DataRoot, "worktrees", left.IntakeId), "rev-parse", "--git-path", "HEAD");
        var rightHead = await GitProcess.RequiredAsync(Path.Combine(fx.DataRoot, "worktrees", right.IntakeId), "rev-parse", "--git-path", "HEAD");
        Expect(Path.GetFullPath(leftIndex) != Path.GetFullPath(rightIndex) && Path.GetFullPath(leftHead) != Path.GetFullPath(rightHead), "intakes shared index or HEAD");
    }

    private static async Task TestFreshRootAsync()
    {
        await using var fx = await Fixture.CreateAsync("fresh");
        var driven = await fx.DriveToExecuteAsync("task-advisor", "fresh", "fresh-1", ("ask", "notion-fetch", NotionFetchArgs()));
        var freshRoot = Path.Combine(fx.Root, "fresh-data");
        Directory.CreateDirectory(freshRoot);
        var fresh = new RuntimeHost(fx.Catalog, freshRoot, fx.Remote, "main");
        var resumed = await fresh.AcceptAsync(fx.Request("task-advisor", "production", "room", "message", "fresh", "fresh-1", null));
        Expect(Str(resumed, "intake_id") == driven.IntakeId && Code(resumed) == "handoff_unconfirmed", "fresh data root reissued a published handoff");
        Expect(Kind(resumed) != "execute_operation", "fresh data root returned execute");
    }

    private static async Task TestFollowUpJudgmentAsync()
    {
        await using var fx = await Fixture.CreateAsync("judge");
        var accepted = await fx.AcceptAsync("x-post-watcher", "production", "thread", "judge", "judge-1");
        var firstRequest = Str(accepted, "decision_request_id");
        var handed = await fx.Host.SubmitDecisionAsync(Str(accepted, "intake_id"), Decision(accepted, "judge", [], ("fetch", "x-fetch", XFetchArgs())));
        Expect(Kind(handed) == "execute_operation", "follow-up judgment did not hand off the preceding operation");
        var next = await fx.ResultAsync(Str(accepted, "intake_id"), handed, "succeeded", "[]");
        Expect(Code(next) == "decision_required" && Str(next, "decision_request_id") != firstRequest, "completed preceding operation did not ask for another judgment");
        var operationId = Str(handed, "operation_id");
        var reply = await fx.Host.SubmitDecisionAsync(Str(accepted, "intake_id"), Decision(next, "complete", [Update("shared-profile", "関心: 安定", "関心: 結果後", "result-" + operationId)], ("reply", "native-reply", new JsonObject { ["body"] = "追加判断" })));
        Expect(Kind(reply) == "present_native_reply" && Str(reply, "body") == "追加判断", "second judgment did not present its reply");
        Expect((await fx.ShowAsync(fx.Catalog.GetResource("shared-profile").RelativePath)).Contains("関心: 結果後", StringComparison.Ordinal), "follow-up judgment could not cite the result");
        var state = fx.Load(Str(accepted, "intake_id"));
        Expect(state.Operations.Count == 2 && state.Operations[0].OperationId != state.Operations[1].OperationId, "follow-up judgment reused the first operation");
        Expect(Kind(await fx.Host.ResumeAsync(Str(accepted, "intake_id"))) != "present_native_reply", "follow-up reply was presented again");
    }

    private static string Decision(JsonObject accepted, string continuation, JsonObject[] updates, params (string Key, string Capability, JsonObject Arguments)[] operations)
    {
        var array = new JsonArray();
        foreach (var operation in operations)
        {
            JsonNode item = new JsonObject
            {
                ["local_key"] = operation.Key,
                ["capability_id"] = operation.Capability,
                ["arguments"] = operation.Arguments
            };
            array.Add(item);
        }
        var memory = new JsonArray();
        foreach (var update in updates) memory.Add((JsonNode)update);
        return new JsonObject
        {
            ["decision_request_id"] = Str(accepted, "decision_request_id"),
            ["context_revision"] = Str(accepted, "context_revision"),
            ["reason"] = "fixture",
            ["facts"] = new JsonArray(),
            ["memory_updates"] = memory,
            ["operations"] = array,
            ["continuation"] = continuation
        }.ToJsonString();
    }

    private static async Task TestDecisionRequestSeparatesPublicationAsync()
    {
        await using var fx = await Fixture.CreateAsync("request-tx");
        var accepted = await fx.AcceptAsync("x-post-watcher", "production", "thread", "again", "req-1");
        var first = Decision(accepted, "judge", [], ("fetch", "x-fetch", XFetchArgs()));
        var handed = await fx.Host.SubmitDecisionAsync(Str(accepted, "intake_id"), first);
        Expect(Kind(handed) == "execute_operation", "first request was not handed off");
        var firstTx = fx.Load(Str(accepted, "intake_id")).Transactions.Last(item => item.Purpose == "decision").TransactionId;
        var retried = await fx.Host.SubmitDecisionAsync(Str(accepted, "intake_id"), first);
        Expect(Kind(retried) != "execute_operation", "same decision request minted another handoff");
        var next = await fx.ResultAsync(Str(accepted, "intake_id"), handed, "succeeded", "[]");
        Expect(Code(next) == "decision_required", "a follow-up judgment was skipped");
        var second = Decision(next, "judge", [], ("fetch", "x-fetch", XFetchArgs()));
        var again = await fx.Host.SubmitDecisionAsync(Str(accepted, "intake_id"), second);
        Expect(Kind(again) == "execute_operation", "same content on a new decision request was not handed off");
        var secondTx = fx.Load(Str(accepted, "intake_id")).Transactions.Last(item => item.Purpose == "decision").TransactionId;
        Expect(secondTx != firstTx && Str(again, "operation_id") != Str(handed, "operation_id"), "new decision request reused the first publication");
    }

    private static async Task TestRecoverKeepsNewerResultAsync()
    {
        await using var fx = await Fixture.CreateAsync("recover-old");
        var driven = await fx.DriveToExecuteAsync("x-post-watcher", "keep", "keep-1",
            ("fetch", "x-fetch", XFetchArgs("1")),
            ("again", "x-fetch", XFetchArgs("2")));
        var decisionTx = fx.Load(driven.IntakeId).Transactions.First(item => item.Purpose == "decision").TransactionId;
        var saved = await fx.ResultAsync(driven.IntakeId, driven.Action, "succeeded", "kept");
        Expect(Kind(saved) == "execute_operation" && Code(saved) != "decision_required", "unchanged premise asked for another judgment");
        var recovered = await fx.Host.RecoverPublicationAsync(decisionTx);
        Expect(Kind(recovered) != "execute_operation", "old publication recovery reissued the first operation");
        var state = fx.Load(driven.IntakeId);
        Expect(state.Operations[0].ResultStatus == "succeeded" && state.Operations[1].State == "handed_off", "old publication recovery rolled back the newer result");
        var resume = await fx.Host.ResumeAsync(driven.IntakeId);
        Expect(Code(resume) == "handoff_unconfirmed" && Str(resume, "operation_id") == Str(saved, "operation_id"), "resume after an old recovery lost the current handoff");
    }

    private static async Task TestCurrentResultFailureResumesAsync()
    {
        await using var fx = await Fixture.CreateAsync("resume-result");
        fx.InstallFailOnceHook();
        var driven = await fx.DriveToExecuteAsync("x-post-watcher", "two", "two-1",
            ("fetch", "x-fetch", XFetchArgs("1")),
            ("next", "x-fetch", XFetchArgs("2")));
        var requestId = fx.Load(driven.IntakeId).DecisionRequestId;
        await File.WriteAllTextAsync(Path.Combine(fx.Remote, "fail-once"), "1", Utf8);
        var result = ResultJson(driven.Action, "succeeded", "external-ok", fx.NamespaceName, "production");
        var failed = await fx.Host.ReturnResultAsync(driven.IntakeId, Str(driven.Action, "operation_id"), result);
        Expect(Code(failed) == "publication_blocked", "result push failure was treated as success");
        var transactionId = TransactionId(fx, driven.IntakeId, "result-" + Str(driven.Action, "operation_id"));
        var recovered = await fx.Host.RecoverPublicationAsync(transactionId);
        Expect(Code(recovered) == "publication_recovered" && Kind(recovered) != "execute_operation", "result recovery returned the next operation");
        Expect(fx.Load(driven.IntakeId).Operations[0].ResultStatus == "succeeded", "result recovery dropped the preserved result");
        var resume = await fx.Host.ResumeAsync(driven.IntakeId);
        Expect(Code(resume) == "result_recorded" && Str(resume, "decision_request_id") == requestId, "current result failure stayed stuck or asked for another judgment");
        var continued = await fx.Host.ReturnResultAsync(driven.IntakeId, Str(driven.Action, "operation_id"), result);
        Expect(Kind(continued) == "execute_operation" && Str(continued, "capability_id") == "x-fetch", "returning the same result did not hand off the next operation");
        Expect(fx.Load(driven.IntakeId).DecisionRequestId == requestId, "continuing the next operation started another judgment");
    }

    private static async Task TestNextHandoffStopsWhenPremiseChangesAsync()
    {
        await using var fx = await Fixture.CreateAsync("next-premise");
        var driven = await fx.DriveToExecuteAsync("x-post-watcher", "split", "split-1",
            ("fetch", "x-fetch", XFetchArgs("1")),
            ("next", "x-fetch", XFetchArgs("2")));
        var requestId = fx.Load(driven.IntakeId).DecisionRequestId;
        await fx.PushFileAsync(fx.Catalog.GetResource("shared-profile").RelativePath, "# profile\n関心: 途中\n");
        var saved = await fx.ResultAsync(driven.IntakeId, driven.Action, "succeeded", "seen");
        Expect(Code(saved) == "premise_changed" && Kind(saved) != "execute_operation", "a changed premise still handed off the next operation");
        var state = fx.Load(driven.IntakeId);
        Expect(state.Operations[0].ResultStatus == "succeeded" && state.Operations[1].State != "handed_off", "the observed result was dropped or the next operation was handed off");
        Expect(state.DecisionRequestId == requestId && state.Progress != "needs_decision", "a changed premise started another judgment");
        var raw = ResultJson(driven.Action, "succeeded", "seen", fx.NamespaceName, "production");
        Expect((await fx.ShowAsync("runtime/evidence/results/" + Str(driven.Action, "operation_id") + "/" + Hashing.Sha256(raw) + ".json")).Contains("seen", StringComparison.Ordinal), "the observed result was not published");
    }

    private static async Task TestUninspectedWriteStopsAsync()
    {
        await using var fx = await Fixture.CreateAsync("uninspected");
        var task = await fx.AcceptAsync("task-advisor", "production", "room", "ask", "ask-1");
        var asked = await fx.Host.SubmitDecisionAsync(Str(task, "intake_id"), Decision(task, "complete", [], ("ask", "notion-question", new JsonObject())));
        Expect(Code(asked) == "capability_uninspected" && Kind(asked) != "execute_operation", "an uninspected question was handed off");
        var digest = await fx.AcceptAsync("digest-advisor", "production", "thread", "save direct", "save-direct-1");
        var directSave = await fx.Host.SubmitDecisionAsync(Str(digest, "intake_id"), Decision(digest, "complete", [],
            ("save", "notion-append", new JsonObject { ["body"] = "https://example.invalid/post" })));
        Expect(Code(directSave) == "capability_forbidden" && Kind(directSave) != "execute_operation", "an uninspected append save was handed off");
        var readThenWrite = await fx.AcceptAsync("task-advisor", "production", "room", "read then ask", "save-1");
        var handed = await fx.Host.SubmitDecisionAsync(Str(readThenWrite, "intake_id"), Decision(readThenWrite, "complete", [],
            ("fetch", "notion-fetch", NotionFetchArgs()),
            ("ask", "notion-question", new JsonObject { ["target"] = "課題", ["question"] = "完了しましたか？" })));
        Expect(Kind(handed) == "execute_operation" && Str(handed, "capability_id") == "notion-fetch", "a read before an uninspected write was not handed off");
        var stopped = await fx.ResultAsync(Str(readThenWrite, "intake_id"), handed, "succeeded", "row");
        Expect(Code(stopped) == "capability_uninspected" && Kind(stopped) != "execute_operation", "an uninspected question was handed off after the fetch");
        var state = fx.Load(Str(readThenWrite, "intake_id"));
        Expect(state.Operations[0].ResultStatus == "succeeded" && state.Operations[1].State != "handed_off", "the fetch result was dropped or the question was handed off");
    }

    private static async Task TestPolicySnapshotStopsNextHandoffAsync()
    {
        await using var fx = await Fixture.CreateAsync("policy");
        var policy = Path.Combine(fx.Root, "role.md");
        await File.WriteAllTextAsync(policy, "role-v1\n", Utf8);
        var accepted = await fx.AcceptAsync("x-post-watcher", "production", "thread", "policy", "policy-1");
        await fx.Host.BindPolicySnapshotAsync(Str(accepted, "intake_id"), policy);
        var bound = fx.Load(Str(accepted, "intake_id"));
        accepted["context_revision"] = bound.ContextRevision;
        var handed = await fx.Host.SubmitDecisionAsync(Str(accepted, "intake_id"), Decision(accepted, "complete", [],
            ("fetch", "x-fetch", XFetchArgs("1")),
            ("next", "x-fetch", XFetchArgs("2"))));
        Expect(Kind(handed) == "execute_operation", "a bound policy snapshot blocked the first handoff");
        Expect(fx.Load(Str(accepted, "intake_id")).PolicySnapshotHash == Hashing.Sha256("role-v1\n"), "policy snapshot hash was not recorded");
        await File.WriteAllTextAsync(policy, "role-v2\n", Utf8);
        var stopped = await fx.ResultAsync(Str(accepted, "intake_id"), handed, "succeeded", "kept");
        Expect(Code(stopped) == "premise_changed" && Kind(stopped) != "execute_operation", "a changed policy snapshot still handed off the next operation");
        Expect(fx.Load(Str(accepted, "intake_id")).Operations[0].ResultStatus == "succeeded", "a policy change dropped the observed result");
    }

    private static async Task TestAgentOutputIsNotRepairedAsync()
    {
        await using var fx = await Fixture.CreateAsync("agent");
        var x = await fx.AcceptAsync("x-post-watcher", "production", "thread", "保存しない", "agent-1");
        var denied = Decision(x, "complete", [], ("save", "notion-append", new JsonObject { ["body"] = "https://example.invalid/post" }));
        var rejected = await fx.Host.SubmitAgentDecisionAsync(Str(x, "intake_id"), denied, "stdout-raw", "stderr-raw", 0);
        Expect(Code(rejected) == "capability_forbidden", "runtime treated the save prohibition sentence as the capability check");
        Expect(await File.ReadAllTextAsync(Path.Combine(fx.DataRoot, "agent", Str(x, "decision_request_id"), "stdout.txt"), Utf8) == "stdout-raw", "agent stdout was not preserved");

        var x2 = await fx.AcceptAsync("x-post-watcher", "production", "thread", "fence", "agent-2");
        var fenced = "```json\n" + Decision(x2, "complete", [], ("fetch", "x-fetch", XFetchArgs())) + "\n```";
        var invalid = await fx.Host.SubmitAgentDecisionAsync(Str(x2, "intake_id"), fenced, "out", "", 0);
        Expect(Code(invalid) == "decision_invalid", "fenced model output was repaired into a decision");
        Expect(File.Exists(Path.Combine(fx.DataRoot, "decisions", Hashing.Sha256(fenced) + ".json")), "unrepaired model output was discarded");
        Expect(fx.Load(Str(x2, "intake_id")).Operations.Count == 0, "invalid model output created an operation");
        var incomplete = JsonHelp.ParseObject(Decision(x2, "judge", [], ("fetch", "x-fetch", XFetchArgs())));
        incomplete.Remove("memory_updates");
        var operations = (JsonArray)incomplete["operations"]!;
        var operation = (JsonObject)operations[0]!;
        operation.Remove("local_key");
        operation.Remove("arguments");
        var shape = await fx.Host.SubmitAgentDecisionAsync(Str(x2, "intake_id"), incomplete.ToJsonString(), "shape-out", "", 0);
        Expect(Code(shape) == "decision_invalid", "a decision missing required fields escaped as a process failure");
        Expect(fx.Load(Str(x2, "intake_id")).Operations.Count == 0, "incomplete model output created an operation");
    }

    private static async Task TestOwnMemoryUpdateAllowsNextHandoffAsync()
    {
        await using var fx = await Fixture.CreateAsync("own-memory");
        var accepted = await fx.AcceptAsync("x-post-watcher", "production", "thread", "own update", "own-1");
        var handed = await fx.Host.SubmitDecisionAsync(Str(accepted, "intake_id"), Decision(accepted, "complete",
            [Update("shared-profile", "関心: 安定", "関心: 自分の更新")],
            ("fetch", "x-fetch", XFetchArgs("1")),
            ("next", "x-fetch", XFetchArgs("2"))));
        Expect(Kind(handed) == "execute_operation" && Str(handed, "capability_id") == "x-fetch", "a decision with its own memory update did not hand off the first read");
        var continued = await fx.ResultAsync(Str(accepted, "intake_id"), handed, "succeeded", "seen");
        Expect(Kind(continued) == "execute_operation" && Str(continued, "capability_id") == "x-fetch", "the decision's own memory update stopped the next operation: " + continued.ToJsonString());
        Expect(Str(continued, "operation_id") != Str(handed, "operation_id"), "the next operation reused the first operation");
        Expect((await fx.ShowAsync(fx.Catalog.GetResource("shared-profile").RelativePath)).Contains("関心: 自分の更新", StringComparison.Ordinal), "the decision memory update was not published");

        await using var external = await Fixture.CreateAsync("own-memory-external");
        var other = await external.AcceptAsync("x-post-watcher", "production", "thread", "external after own", "own-2");
        var started = await external.Host.SubmitDecisionAsync(Str(other, "intake_id"), Decision(other, "complete",
            [Update("shared-profile", "関心: 安定", "関心: 自分の更新")],
            ("fetch", "x-fetch", XFetchArgs("1")),
            ("next", "x-fetch", XFetchArgs("2"))));
        await external.PushFileAsync(external.Catalog.GetResource("shared-profile").RelativePath, "# profile\n関心: 他人\n");
        var stopped = await external.ResultAsync(Str(other, "intake_id"), started, "succeeded", "kept");
        Expect(Code(stopped) == "premise_changed" && Kind(stopped) != "execute_operation", "an external memory change after the decision was ignored");
        Expect(external.Load(Str(other, "intake_id")).Operations[0].ResultStatus == "succeeded", "an external change dropped the observed result");
    }

    private static async Task TestRecoverKeepsResultMismatchAsync()
    {
        await using var fx = await Fixture.CreateAsync("recover-mismatch");
        var driven = await fx.DriveToExecuteAsync("x-post-watcher", "mismatch", "mis-1", ("fetch", "x-fetch", XFetchArgs()));
        var decisionTx = fx.Load(driven.IntakeId).Transactions.First(item => item.Purpose == "decision").TransactionId;
        var bad = JsonHelp.ParseObject(ResultJson(driven.Action, "succeeded", "wrong", fx.NamespaceName, "production"));
        bad["operation_id"] = "op_0000000000000000";
        var rejected = await fx.Host.ReturnResultAsync(driven.IntakeId, Str(driven.Action, "operation_id"), bad.ToJsonString());
        Expect(Code(rejected) == "result_mismatch", "a mismatched result id was accepted");
        var recovered = await fx.Host.RecoverPublicationAsync(decisionTx);
        Expect(Kind(recovered) != "execute_operation" && Code(recovered) == "publication_recovered", "recovery of the old decision reissued the operation");
        Expect(fx.Load(driven.IntakeId).BlockCode == "result_mismatch", "recovery replaced the result mismatch stop");
        Expect(Code(await fx.Host.ResumeAsync(driven.IntakeId)) == "result_mismatch", "resume lost the result mismatch stop");
    }

    private static async Task TestCatalogLoadAndResolutionAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "bot-catalog-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var customCapsPath = Path.Combine(root, "custom-caps.json");
            await File.WriteAllTextAsync(customCapsPath, """
                {
                  "capabilities": [{ "capability_id": "custom", "effect": "read", "description": "Custom read", "required_arguments": ["target"] }],
                  "resources": [{ "resource_id": "r1", "path": "bots/b1/state.md", "writers": ["b1"] }],
                  "bots": [{ "bot_id": "b1", "outreach": false, "resources": ["r1"], "capabilities": ["custom"] }]
                }
                """, Utf8);
            var customCatalog = BotCatalog.Load(customCapsPath);
            Expect(customCatalog.UsesCustomCapabilities && customCatalog.AllowsRegisteredFetch(customCatalog.GetBot("b1"), "custom"),
                "valid top-level custom capabilities array should load");

            var invalidCustomCapsPath = Path.Combine(root, "invalid-custom-caps.json");
            await File.WriteAllTextAsync(invalidCustomCapsPath, """
                {
                  "capabilities": [{ "capability_id": "custom", "effect": "read" }],
                  "resources": [{ "resource_id": "r1", "path": "bots/b1/state.md", "writers": ["b1"] }],
                  "bots": [{ "bot_id": "b1", "outreach": false, "resources": ["r1"], "capabilities": ["custom"] }]
                }
                """, Utf8);
            Expect((await ThrowsAsync(() => { BotCatalog.Load(invalidCustomCapsPath); return Task.CompletedTask; })).Code == "catalog_invalid",
                "custom capability missing required fields should be rejected");

            var unknownCapPath = Path.Combine(root, "unknown-cap.json");
            await File.WriteAllTextAsync(unknownCapPath, """
                {
                  "resources": [{ "resource_id": "r1", "path": "bots/b1/state.md", "writers": ["b1"] }],
                  "bots": [{ "bot_id": "b1", "outreach": false, "resources": ["r1"], "capabilities": ["news-fetch"] }]
                }
                """, Utf8);
            Expect((await ThrowsAsync(() => { BotCatalog.Load(unknownCapPath); return Task.CompletedTask; })).Code == "catalog_invalid",
                "unknown capability in catalog should be rejected");

            var traversalPath = Path.Combine(root, "traversal.json");
            await File.WriteAllTextAsync(traversalPath, """
                {
                  "resources": [{ "resource_id": "r1", "path": "../escape.md", "writers": ["b1"] }],
                  "bots": [{ "bot_id": "b1", "outreach": false, "resources": ["r1"], "capabilities": ["native-reply"] }]
                }
                """, Utf8);
            Expect((await ThrowsAsync(() => { BotCatalog.Load(traversalPath); return Task.CompletedTask; })).Code == "path",
                "path traversal in catalog resource path should be rejected");

            var prevCwd = Environment.CurrentDirectory;
            try
            {
                Environment.CurrentDirectory = root;
                Expect((await ThrowsAsync(() => { BotCatalog.Resolve(new Dictionary<string, string>()); return Task.CompletedTask; })).Code == "usage",
                    "missing default bots/catalog.json should fail with usage");
            }
            finally
            {
                Environment.CurrentDirectory = prevCwd;
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static async Task TestSubmoduleGitlinkCompatibilityAsync()
    {
        await using var fx = await Fixture.CreateAsync("submodule", withSubmoduleGitlink: true);
        var flags = new Dictionary<string, string>
        {
            ["catalog"] = fx.CatalogPath,
            ["data-root"] = fx.DataRoot,
            ["remote"] = fx.Remote,
            ["event"] = "submod-1",
            ["bot"] = "x-post-watcher",
            ["trigger"] = "chat",
            ["text-file"] = Path.Combine(fx.Root, "submod-input.txt")
        };
        await File.WriteAllTextAsync(flags["text-file"], "submodule test update", Utf8);
        var updated = await Outreach.RunAsync("start", flags, async round =>
        {
            var agentRoot = Path.GetDirectoryName(round)!;
            var eventDir = Path.GetDirectoryName(agentRoot)!;
            var worktree = Path.Combine(agentRoot, "workspace");
            Expect(Directory.Exists(Path.Combine(worktree, "harness")), "gitlink directory should exist in worktree");
            var profileFile = Path.Combine(worktree, fx.Catalog.GetResource("shared-profile").RelativePath);
            File.WriteAllText(profileFile, File.ReadAllText(profileFile, Utf8).Replace("関心: 安定", "関心: サブモジュール確認", StringComparison.Ordinal), Utf8);
            var st = JsonHelp.ParseObject(File.ReadAllText(Path.Combine(eventDir, "state.json"), Utf8));
            await Outreach.CompleteAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["catalog"] = fx.CatalogPath,
                ["data-root"] = fx.DataRoot,
                ["event-id"] = Path.GetFileName(eventDir),
                ["turn-token"] = JsonHelp.RequiredString(st, "turn_token"),
                ["outcome"] = "updated",
                ["reason"] = "submodule compatibility"
            });
            return new AgentRun(0, "", "", false);
        });
        Expect(updated["status"]?.ToString() == "finished", "Outreach with submodule gitlink failed");
        Expect((await fx.ShowAsync(fx.Catalog.GetResource("shared-profile").RelativePath)).Contains("関心: サブモジュール確認", StringComparison.Ordinal),
            "memory update failed when repo contains submodule gitlink");
        var tree = await GitProcess.RequiredAsync(fx.Remote, "ls-tree", "main", "harness");
        Expect(tree.Contains("160000 commit ", StringComparison.Ordinal), "submodule gitlink was lost or modified: " + tree);
        var gitReadErr = await ThrowsAsync(() => new Publisher(fx.Catalog, fx.DataRoot, fx.Remote, "main", null).TryReadOriginTextAsync("harness"));
        Expect(gitReadErr.Code == "git", "git read failure for existing ls-tree entry returned null instead of failing");
    }

    private static async Task TestRemediatedBoundariesAsync()
    {
        // SI-001: Symlink / NTFS junction escaping root must fail PathSafety.Combine.
        var linkTestRoot = Path.Combine(Path.GetTempPath(), "bot-link-test-" + Guid.NewGuid().ToString("N")[..8]);
        var workRoot = Path.Combine(linkTestRoot, "work");
        var outsideDir = Path.Combine(linkTestRoot, "outside");
        Directory.CreateDirectory(workRoot);
        Directory.CreateDirectory(outsideDir);
        await File.WriteAllTextAsync(Path.Combine(outsideDir, "secret.txt"), "secret", Utf8);
        var junctionPath = Path.Combine(workRoot, "escape-link");
        try
        {
            var createdLink = false;
            if (OperatingSystem.IsWindows())
            {
                var start = new System.Diagnostics.ProcessStartInfo("cmd", $"/c mklink /J \"{junctionPath}\" \"{outsideDir}\"")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var proc = System.Diagnostics.Process.Start(start);
                if (proc is not null)
                {
                    await proc.WaitForExitAsync();
                    createdLink = proc.ExitCode == 0;
                }
            }
            else
            {
                Directory.CreateSymbolicLink(junctionPath, outsideDir);
                createdLink = true;
            }
            if (createdLink)
            {
                Expect((await ThrowsAsync(() => { PathSafety.Combine(workRoot, "escape-link/secret.txt"); return Task.CompletedTask; })).Code == "path",
                    "symlink/junction escape outside root was accepted by PathSafety.Combine");
            }
        }
        finally
        {
            if (Directory.Exists(junctionPath)) Directory.Delete(junctionPath, false);
            if (Directory.Exists(linkTestRoot)) Directory.Delete(linkTestRoot, true);
        }

        // SI-002: ReturnResultAsync rejects native-reply without mutating state so RecordDeliveryAsync still succeeds.
        await using var replyFx = await Fixture.CreateAsync("reply-guard");
        var presented = await replyFx.DriveToExecuteAsync("digest-advisor", "reply", "reply-guard-1",
            ("reply", "native-reply", new JsonObject { ["body"] = "返信本文" }));
        var opId = Str(presented.Action, "operation_id");
        var replyArgs = new JsonObject { ["body"] = "返信本文" }.ToJsonString();
        var nativeReturnJson = new JsonObject
        {
            ["operation_id"] = opId,
            ["capability_id"] = "native-reply",
            ["namespace"] = replyFx.NamespaceName,
            ["environment"] = "production",
            ["request_hash"] = Hashing.Sha256("native-reply\n" + replyArgs),
            ["status"] = "succeeded",
            ["body"] = "sent"
        }.ToJsonString();
        var rejectedReturn = await replyFx.Host.ReturnResultAsync(presented.IntakeId, opId, nativeReturnJson);
        Expect(Code(rejectedReturn) == "delivery_use_record_delivery" && Str(rejectedReturn, "resume") == "record_delivery",
            "ReturnResultAsync did not reject native-reply cleanly: " + rejectedReturn.ToJsonString());
        Expect(replyFx.Load(presented.IntakeId).Operations[0].State == "handed_off",
            "ReturnResultAsync mutated native-reply operation state");
        var delivered = await replyFx.Host.RecordDeliveryAsync(opId, new JsonObject
        {
            ["operation_id"] = opId,
            ["body_sha256"] = Hashing.Sha256("返信本文"),
            ["statement"] = "shown"
        }.ToJsonString());
        Expect(Kind(delivered) == "finished" && Str(delivered, "reason") == "delivery_recorded",
            "RecordDeliveryAsync failed after rejected ReturnResultAsync");

        // SI-003: Non-string sources element in MemoryDiff throws RuntimeFailure("memory_source") instead of InvalidOperationException.
        await using var srcFx = await Fixture.CreateAsync("mem-source");
        var acc = await srcFx.AcceptAsync("x-post-watcher", "production", "thread", "non-string source", "src-type-1");
        var badUpdate = new JsonObject
        {
            ["resource_id"] = "shared-profile",
            ["before"] = "関心: 安定",
            ["after"] = "関心: 更新",
            ["sources"] = new JsonArray(123)
        };
        var badRes = await srcFx.Host.SubmitDecisionAsync(Str(acc, "intake_id"), Decision(acc, "complete", [badUpdate]));
        Expect(Code(badRes) == "memory_source", "non-string source did not return memory_source: " + badRes.ToJsonString());

        // SI-006: Publisher.RemotesMatch enforces case-sensitive URL paths and platform-aware local path comparison.
        Expect(Publisher.RemotesMatch("https://github.com/org/Repo.git", "https://GITHUB.COM/org/Repo.git"),
            "identical URL path with different host casing should match");
        Expect(!Publisher.RemotesMatch("https://github.com/org/Repo.git", "https://github.com/org/repo.git"),
            "different URL path casing matched as identical remote");
        Expect(!Publisher.RemotesMatch("git@github.com:org/Repo.git", "git@github.com:org/repo.git"),
            "different SCP URL path casing matched as identical remote");
    }

    private static async Task TestDecisionPromptStatesRequiredFieldsAsync()
    {
        await using var fx = await Fixture.CreateAsync("prompt");
        foreach (var botId in new[] { "x-post-watcher", "digest-advisor", "task-advisor" })
        {
            var prompt = AgentAdapter.DecisionPrompt(fx.Catalog, fx.Catalog.GetBot(botId));
            Expect(prompt.Contains(AgentAdapter.TaskBoundary) && !prompt.Contains("Webの検索や取得はしない"),
                "judge imposed a research method");
            Expect(prompt.Contains("\"memory_updates\": []", StringComparison.Ordinal), botId + ": missing empty memory_updates rule");
            Expect(prompt.Contains("\"operations\": []", StringComparison.Ordinal), botId + ": missing empty operations rule");
            Expect(prompt.Contains("\"local_key\"", StringComparison.Ordinal)
                && prompt.Contains("\"arguments\":", StringComparison.Ordinal)
                && prompt.Contains("引数が無くても空オブジェクトにする", StringComparison.Ordinal),
                botId + ": missing operation local_key and arguments rules");
        }
        var digestPrompt = AgentAdapter.DecisionPrompt(fx.Catalog, fx.Catalog.GetBot("digest-advisor"));
        Expect(digestPrompt.Contains("digest-state", StringComparison.Ordinal)
            && !digestPrompt.Contains("notion-append", StringComparison.Ordinal)
            && digestPrompt.Contains("native-reply", StringComparison.Ordinal)
            && !digestPrompt.Contains("watcher-state", StringComparison.Ordinal)
            && !digestPrompt.Contains("x-fetch", StringComparison.Ordinal),
            "digest-advisor judge prompt leaked incompatible fields");
        var taskPrompt = AgentAdapter.DecisionPrompt(fx.Catalog, fx.Catalog.GetBot("task-advisor"));
        Expect(taskPrompt.Contains("task-progress", StringComparison.Ordinal)
            && taskPrompt.Contains("notion-fetch", StringComparison.Ordinal)
            && taskPrompt.Contains("notion-question", StringComparison.Ordinal)
            && !taskPrompt.Contains("x-fetch", StringComparison.Ordinal),
            "task-advisor judge prompt contained incompatible fields");
        var xPrompt = AgentAdapter.DecisionPrompt(fx.Catalog, fx.Catalog.GetBot("x-post-watcher"));
        Expect(xPrompt.Contains("watcher-state", StringComparison.Ordinal)
            && xPrompt.Contains("x-fetch", StringComparison.Ordinal)
            && !xPrompt.Contains("notion-append", StringComparison.Ordinal),
            "x-post-watcher judge prompt missing expected fields");
    }

    private static JsonObject XFetchArgs(string query = "Codex") => new() { ["kind"] = "search", ["query"] = query };
    private static JsonObject NotionFetchArgs(string target = "確認対象の項目") => new() { ["target"] = target };

    private static async Task TestResultSurvivesPremiseChangeAsync()
    {
        await using var fx = await Fixture.CreateAsync("result-premise");
        var driven = await fx.DriveToExecuteAsync("x-post-watcher", "later", "later-1", ("fetch", "x-fetch", XFetchArgs()));
        await fx.PushFileAsync(fx.Catalog.GetResource("shared-profile").RelativePath, "# profile\n関心: 後から\n");
        var saved = await fx.ResultAsync(driven.IntakeId, driven.Action, "succeeded", "observed");
        Expect(Kind(saved) == "finished" && Str(saved, "reason") == "completed", "an observed result was blocked by a later profile change: " + saved.ToJsonString());
    }

    private static async Task TestDeliveryRetryAsync()
    {
        await using var fx = await Fixture.CreateAsync("delivery");
        fx.InstallFailOnceHook();
        await File.WriteAllTextAsync(Path.Combine(fx.Remote, "fail-once"), "1", Utf8);
        var accepted = await fx.AcceptAsync("digest-advisor", "production", "thread", "unsent", "unsent-1");
        var blocked = await fx.Host.SubmitDecisionAsync(Str(accepted, "intake_id"), Decision(accepted, "complete", [], ("reply", "native-reply", new JsonObject { ["body"] = "未公開" })));
        Expect(Code(blocked) == "publication_blocked", "unsent reply was handed off");
        var planned = fx.Load(Str(accepted, "intake_id")).Operations[0];
        var unsent = new JsonObject { ["operation_id"] = planned.OperationId, ["body_sha256"] = Hashing.Sha256("未公開"), ["statement"] = "shown" }.ToJsonString();
        var rejected = await ThrowsAsync(() => fx.Host.RecordDeliveryAsync(planned.OperationId, unsent));
        Expect(rejected.Code == "delivery_not_handed_off", "delivery was accepted before handoff");

        var presented = await fx.DriveToExecuteAsync("x-post-watcher", "retry", "retry-1", ("reply", "native-reply", new JsonObject { ["body"] = "再公開" }));
        await File.WriteAllTextAsync(Path.Combine(fx.Remote, "fail-once"), "1", Utf8);
        var evidence = new JsonObject { ["operation_id"] = Str(presented.Action, "operation_id"), ["body_sha256"] = Hashing.Sha256("再公開"), ["statement"] = "shown" }.ToJsonString();
        var failed = await fx.Host.RecordDeliveryAsync(Str(presented.Action, "operation_id"), evidence);
        Expect(Code(failed) == "publication_blocked", "failed delivery publication was reported as recorded");
        var retried = await fx.Host.RecordDeliveryAsync(Str(presented.Action, "operation_id"), evidence);
        Expect(Str(retried, "reason") == "delivery_recorded", "delivery retry did not publish the preserved evidence");
    }

    private static JsonObject Update(string resourceId, string before, string after, string source = "intake") => new()
    {
        ["resource_id"] = resourceId,
        ["before"] = before,
        ["after"] = after,
        ["sources"] = new JsonArray(JsonValue.Create(source))
    };

    private static string ResultJson(JsonObject action, string status, string body, string namespaceName, string environment, string? externalRef = null)
    {
        var capability = Str(action, "capability_id");
        var arguments = action["arguments"]!.ToJsonString();
        var json = new JsonObject
        {
            ["operation_id"] = Str(action, "operation_id"),
            ["capability_id"] = capability,
            ["namespace"] = namespaceName,
            ["environment"] = environment,
            ["request_hash"] = Hashing.Sha256(capability + "\n" + arguments),
            ["status"] = status,
            ["body"] = body
        };
        if (externalRef is not null) json["external_ref"] = externalRef;
        return json.ToJsonString();
    }

    private static string TransactionId(Fixture fx, string intakeId, string prefix)
    {
        var state = fx.Load(intakeId);
        return state.Transactions.Last(item => item.Purpose.StartsWith(prefix, StringComparison.Ordinal)).TransactionId;
    }

    private static string Kind(JsonObject json) => Str(json, "kind");
    private static string Code(JsonObject json) => Str(json, "code");
    private static string Str(JsonObject json, string name) => json[name]?.GetValue<string>() ?? "";

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static bool Distinct(params string[] values) => values.Distinct(StringComparer.Ordinal).Count() == values.Length;

    private static async Task<RuntimeFailure> ThrowsAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (RuntimeFailure ex)
        {
            return ex;
        }
        throw new InvalidOperationException("Expected a runtime failure.");
    }

    public static async Task OutreachAsync()
    {
        var normalArgs = AgentAdapter.GrokStartInfo(".", "prompt", "socket", "log").ArgumentList;
        var evaluationArgs = AgentAdapter.GrokStartInfo(".", "prompt", "socket", "log", 12).ArgumentList;
        foreach (var optionName in new[] { "--tools", "--disallowed-tools", "--no-subagents", "--no-plan", "--permission-mode" })
            Expect(!normalArgs.Contains(optionName) && !evaluationArgs.Contains(optionName), "Backend override: " + optionName);
        Expect(!normalArgs.Contains("--max-turns"), "normal research inherited an evaluation budget");
        var option = evaluationArgs.IndexOf("--max-turns");
        Expect(option >= 0 && evaluationArgs[option + 1] == "12", "explicit evaluation budget lost");
        await using var fx = await Fixture.CreateAsync("outreach");
        var input = Path.Combine(fx.Root, "message.txt");
        File.WriteAllText(input, "この話題は今回だけ見送る");
        var flags = new Dictionary<string, string>
        {
            ["catalog"] = fx.CatalogPath,
            ["data-root"] = fx.DataRoot,
            ["remote"] = fx.Remote,
            ["event"] = "message-1",
            ["bot"] = "digest-advisor",
            ["trigger"] = "chat",
            ["text-file"] = input
        };

        (string EventDir, string EventId, string TurnToken, string Workspace) TurnCtx(string round)
        {
            var agentRoot = Path.GetDirectoryName(round)!;
            var eventDir = Path.GetDirectoryName(agentRoot)!;
            var state = JsonHelp.ParseObject(File.ReadAllText(Path.Combine(eventDir, "state.json")));
            return (eventDir, Path.GetFileName(eventDir), JsonHelp.RequiredString(state, "turn_token"), Path.Combine(agentRoot, "workspace"));
        }

        async Task<AgentRun> CommitComplete(string round, string outcome, string reason, JsonObject? confirmation = null)
        {
            var (eventDir, eventId, token, _) = TurnCtx(round);
            var cFlags = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["catalog"] = fx.CatalogPath,
                ["data-root"] = fx.DataRoot,
                ["event-id"] = eventId,
                ["turn-token"] = token,
                ["outcome"] = outcome,
                ["reason"] = reason
            };
            if (confirmation is not null)
            {
                var confPath = Path.Combine(eventDir, "scratch", "conf.json");
                Directory.CreateDirectory(Path.GetDirectoryName(confPath)!);
                File.WriteAllText(confPath, confirmation.ToJsonString());
                cFlags["confirmation-file"] = confPath;
            }
            await Outreach.CompleteAsync(cFlags);
            return new AgentRun(0, "", "", false);
        }

        async Task<AgentRun> CommitOps(string round, string reason, JsonArray ops, JsonObject? confirmation = null)
        {
            var (eventDir, eventId, token, _) = TurnCtx(round);
            var scratch = Path.Combine(eventDir, "scratch");
            Directory.CreateDirectory(scratch);
            var opsPath = Path.Combine(scratch, "ops.json");
            File.WriteAllText(opsPath, ops.ToJsonString());
            var oFlags = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["catalog"] = fx.CatalogPath,
                ["data-root"] = fx.DataRoot,
                ["event-id"] = eventId,
                ["turn-token"] = token,
                ["reason"] = reason,
                ["operations-file"] = opsPath
            };
            if (confirmation is not null)
            {
                var confPath = Path.Combine(scratch, "conf.json");
                File.WriteAllText(confPath, confirmation.ToJsonString());
                oFlags["confirmation-file"] = confPath;
            }
            await Outreach.RequestOperationsAsync(oFlags);
            return new AgentRun(0, "", "", false);
        }

        Task RecordEffect(string round, string kind, JsonObject arguments, string status, string evidence)
        {
            var (eventDir, eventId, token, _) = TurnCtx(round);
            var scratch = Path.Combine(eventDir, "scratch");
            Directory.CreateDirectory(scratch);
            var argsPath = Path.Combine(scratch, "effect-args.json");
            File.WriteAllText(argsPath, arguments.ToJsonString());
            return Outreach.RecordEffectAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["data-root"] = fx.DataRoot,
                ["event-id"] = eventId,
                ["turn-token"] = token,
                ["kind"] = kind,
                ["arguments-file"] = argsPath,
                ["status"] = status,
                ["evidence"] = evidence
            });
        }

        JsonObject Op(string cap, JsonObject args) => new() { ["capability_id"] = cap, ["arguments"] = args };

        Task<JsonObject> StartComplete(string outcome, string reason, JsonObject? confirmation = null) =>
            Outreach.RunAsync("start", flags, round => CommitComplete(round, outcome, reason, confirmation));

        Task<JsonObject> StartOp(string cap, JsonObject args, string reason = "テスト", JsonObject? confirmation = null) =>
            Outreach.RunAsync("start", flags, round => CommitOps(round, reason, new JsonArray(Op(cap, args)), confirmation));

        const string profilePath = "shared/profile.md";
        var received = await Outreach.RunAsync("start", flags, async round =>
        {
            await fx.PushFileAsync(profilePath, "# profile\n別の記事への反応\n関心: 安定\n");
            var wsFile = Path.Combine(TurnCtx(round).Workspace, profilePath);
            File.WriteAllText(wsFile, File.ReadAllText(wsFile).Replace("関心: 安定", "今回の記事だけ見送り", StringComparison.Ordinal));
            return await CommitComplete(round, "updated", "本人の反応");
        });
        Expect(received["status"]?.ToString() == "finished", "feedback was not published");
        Expect((await fx.ShowAsync(profilePath)).Contains("別の記事への反応\n今回の記事だけ見送り"), "concurrent feedback lost");

        // Overlapping target edit still fails with premise_changed.
        flags["event"] = "same-target";
        var conflict = await ThrowsAsync(() => Outreach.RunAsync("start", flags, async round =>
        {
            await fx.PushFileAsync(profilePath, "# profile\n別の記事への反応\n今回の記事だけ見送り済み\n");
            var wsFile = Path.Combine(TurnCtx(round).Workspace, profilePath);
            File.WriteAllText(wsFile, File.ReadAllText(wsFile).Replace("今回の記事だけ見送り", "変更", StringComparison.Ordinal));
            return await CommitComplete(round, "updated", "訂正");
        }));
        Expect(conflict.Code == "premise_changed", "overlapping feedback changed the target");

        // Generic line-hunk concurrent merge ALSO works on step > 1 and outcome == notify!
        flags["bot"] = "x-post-watcher";
        flags["trigger"] = "routine";
        flags["event"] = "step2-notify-merge";
        await fx.PushFileAsync(profilePath, "# profile\n見出し: 共通\n別の記事への反応\n今回の記事だけ見送り\n");
        var step1Fetch = await StartOp("x-fetch", new JsonObject { ["kind"] = "search", ["query"] = "dotnet" }, "X検索");
        Expect(step1Fetch["status"]?.ToString() == "execute", "step1 fetch not dispatched");
        var step1ResFile = Path.Combine(fx.Root, "step2-merge-receipt.json");
        File.WriteAllText(step1ResFile, new JsonObject { ["operation_id"] = step1Fetch["operation_id"]!.DeepClone(), ["status"] = "succeeded", ["body"] = "ok" }.ToJsonString());
        var step2Notify = await Outreach.RunAsync("result", new Dictionary<string, string>(flags) { ["result-file"] = step1ResFile }, async round =>
        {
            await fx.PushFileAsync(profilePath, "# profile\n見出し: 並行更新\n別の記事への反応\n今回の記事だけ見送り\n");
            var wsFile = Path.Combine(TurnCtx(round).Workspace, profilePath);
            File.WriteAllText(wsFile, File.ReadAllText(wsFile).Replace("今回の記事だけ見送り", "関心: CLI設計", StringComparison.Ordinal));
            return await CommitOps(round, "記事案内と興味更新",
                new JsonArray(Op("native-reply", new JsonObject { ["body"] = "CLI設計の記事です https://example.org/cli" })));
        });
        Expect(step2Notify["status"]?.ToString() == "execute", "step2 notify was blocked");
        var mergedProfileAfterNotify = await fx.ShowAsync(profilePath);
        Expect(mergedProfileAfterNotify.Contains("見出し: 並行更新", StringComparison.Ordinal)
            && mergedProfileAfterNotify.Contains("関心: CLI設計", StringComparison.Ordinal),
            "step>1 notify concurrent memory merge lost updates: " + mergedProfileAfterNotify);

        // Unauthorized workspace edit (role.md) & ignored workspace file throw memory_forbidden cleanly without committing.
        flags["bot"] = "digest-advisor";
        flags["event"] = "forbidden-edit";
        var roleEditErr = await ThrowsAsync(() => Outreach.RunAsync("start", flags, async round =>
        {
            var promptText = File.ReadAllText(Path.Combine(round, "prompt.md"));
            Expect(promptText.Contains("--arguments-file", StringComparison.Ordinal)
                && !promptText.Contains("--arguments-json", StringComparison.Ordinal),
                "prompt should guide --arguments-file instead of --arguments-json");
            var wsRole = Path.Combine(TurnCtx(round).Workspace, "bots/digest-advisor/role.md");
            Directory.CreateDirectory(Path.GetDirectoryName(wsRole)!);
            File.WriteAllText(wsRole, "unauthorized override");
            return await CommitComplete(round, "quiet", "不正書換");
        }));
        Expect(roleEditErr.Code == "memory_forbidden", "editing role.md was permitted");

        await fx.PushFileAsync(".gitignore", "*.tmp\n");
        flags["event"] = "forbidden-ignored";
        var ignoredErr = await ThrowsAsync(() => Outreach.RunAsync("start", flags, async round =>
        {
            var ctx = TurnCtx(round);
            var badIdErr = await ThrowsAsync(() => Outreach.CompleteAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["data-root"] = fx.DataRoot,
                ["event-id"] = "../escape",
                ["turn-token"] = ctx.TurnToken,
                ["outcome"] = "quiet",
                ["reason"] = "bad-id"
            }));
            Expect(badIdErr.Code == "usage", "invalid event-id was accepted");

            var outsidePath = Path.Combine(fx.Root, "outside-ops.json");
            File.WriteAllText(outsidePath, "[]");
            var outsideErr = await ThrowsAsync(() => Outreach.RequestOperationsAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["data-root"] = fx.DataRoot,
                ["event-id"] = ctx.EventId,
                ["turn-token"] = ctx.TurnToken,
                ["reason"] = "outside-file",
                ["operations-file"] = outsidePath
            }, fx.Catalog));
            Expect(outsideErr.Code == "path", "operations-file outside scratch was accepted");

            File.WriteAllText(Path.Combine(ctx.Workspace, "agent-temp.tmp"), "ignored junk");
            return await CommitComplete(round, "quiet", "無視ファイル書込");
        }));
        Expect(ignoredErr.Code == "memory_forbidden", "ignored file in workspace was permitted");

        // Deleting an empty remote file rejects WorkspaceMerges with premise_changed instead of treating missing as empty.
        var emptyDeletePublisher = new Publisher(fx.Catalog, fx.DataRoot, fx.Remote, "main", null);
        await fx.PushFileAsync("bots/digest-advisor/state.md", "");
        var emptyBaseHunks = WorkspaceMemoryDiff.Extract("", "new line\n");
        var missingMergeErr = await ThrowsAsync(() => emptyDeletePublisher.PublishAsync(new PublishRequest(
            "in-empty-del",
            "tx-empty-del",
            Hashing.Sha256("{}"),
            new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal),
            null,
            [new WorkspaceMemoryMerge("digest-state", Hashing.Sha256(""), emptyBaseHunks.Hunks, emptyBaseHunks.EditedTrailingNewline)])));
        Expect(missingMergeErr.Code == "premise_changed", "deleted empty file was recreated by merge: " + missingMergeErr.Code);

        // RecordReceipt includes native-reply so ExternalEffects stays symmetric with Duplicate.
        var symEffects = new JsonArray();
        ExternalEffects.RecordReceipt(symEffects, Op("native-reply", new JsonObject { ["body"] = "hi" }),
            new JsonObject { ["operation_id"] = "op-sym-1", ["status"] = "succeeded" }, 1);
        Expect(symEffects.Count == 1 && ExternalEffects.Duplicate(symEffects, Op("native-reply", new JsonObject { ["body"] = "hi" })) != null,
            "native-reply receipt not tracked for deduplication");

        // Shared feedback from previous commits is visible inside a fresh workspace & missing history.md initializes cleanly.
        flags["bot"] = "x-post-watcher";
        flags["trigger"] = "routine";
        flags["event"] = "message-1";
        var next = await Outreach.RunAsync("start", flags, round =>
        {
            var workspace = TurnCtx(round).Workspace;
            Expect(File.ReadAllText(Path.Combine(workspace, "shared/profile.md")).Contains("関心: CLI設計"), "shared feedback missing");
            return CommitOps(round, "別の投稿", new JsonArray(Op("native-reply", new JsonObject { ["body"] = "新しい投稿" })));
        });
        Expect(next["status"]?.ToString() == "execute", "reply was not handed off");
        var repeat = await StartComplete("quiet", "unused");
        Expect(repeat["status"]?.ToString() == "waiting" && repeat["operation"] == null, "duplicate handoff");
        await fx.PushFileAsync("other.txt", "先行変更");
        fx.InstallFailOnceHook();
        File.WriteAllText(Path.Combine(fx.Remote, "fail-once"), "");
        flags["result-file"] = Path.Combine(fx.Root, "receipt.json");
        File.WriteAllText(flags["result-file"], new JsonObject { ["operation_id"] = next["operation_id"]!.DeepClone(), ["status"] = "prepared" }.ToJsonString());
        try { await Outreach.RunAsync("result", flags); throw new Exception("hook did not reject push"); }
        catch (RuntimeFailure ex) when (ex.Code == "publication_blocked") { }
        var recovered = await Outreach.RunAsync("publish", flags);
        Expect(recovered["status"]?.ToString() == "finished" && recovered["operation"] == null, "recovery replayed reply");
        Expect((await fx.ShowAsync("other.txt")).Contains("先行変更"), "lost concurrent change");

        flags["trigger"] = "chat";
        flags["event"] = "ambiguous";
        var quote = "1番は興味があります";
        File.WriteAllText(input, quote);
        var confirmation = new JsonObject
        {
            ["operation_id"] = next["operation_id"]!.DeepClone(),
            ["body_sha256"] = Hashing.Sha256("新しい投稿"),
            ["source_quote"] = quote
        };
        await StartComplete("updated", "本人反応", confirmation);
        var historyPath = "bots/x-post-watcher/history.md";
        Expect((await GitProcess.RunAsync(fx.Remote, "cat-file", "-e", "main:" + historyPath)).Code != 0, "ambiguous reply confirmed");
        flags["reply-to"] = next["operation_id"]!.ToString();
        flags["event"] = "identified";
        await StartComplete("updated", "本人反応", confirmation);
        var acknowledged = await fx.ShowAsync(historyPath);
        Expect(acknowledged.Contains("## 受領確認") && acknowledged.Contains(flags["reply-to"]), "prepared reply not confirmed");
        flags["event"] = "duplicate-confirmation";
        await StartComplete("updated", "本人反応", confirmation);
        Expect(await fx.ShowAsync(historyPath) == acknowledged, "duplicate confirmation");

        flags.Remove("reply-to");
        flags["event"] = "second-notification";
        flags["trigger"] = "routine";
        var identifiedBody = "話題の投稿 https://example.org/follow-up";
        var second = await StartOp("native-reply", new JsonObject { ["body"] = identifiedBody }, "新規");
        File.WriteAllText(flags["result-file"], new JsonObject { ["operation_id"] = second["operation_id"]!.DeepClone(), ["status"] = "prepared" }.ToJsonString());
        await Outreach.RunAsync("result", flags);
        flags["trigger"] = "chat";
        flags["event"] = "confirmation-with-url";
        quote = "https://example.org/follow-up を紹介してくれてありがとう";
        File.WriteAllText(input, quote);
        confirmation["operation_id"] = second["operation_id"]!.DeepClone();
        confirmation["source_quote"] = quote;
        confirmation["body_sha256"] = Hashing.Sha256(identifiedBody);
        await StartComplete("updated", "URLで対象が明確", (JsonObject)confirmation.DeepClone());
        Expect((await fx.ShowAsync(historyPath)).Contains("operation_id: " + second["operation_id"]), "unique source URL not confirmed");

        // Missing history.md on remote succeeds on native-reply delivery confirmation (history created automatically).
        flags["bot"] = "task-advisor";
        flags["trigger"] = "routine";
        var task = await StartOp("notion-fetch", new JsonObject { ["target"] = "課題" }, "進捗確認");
        Expect(task["status"]?.ToString() == "execute", "missing task fetch");
        File.WriteAllText(flags["result-file"], new JsonObject { ["operation_id"] = task["operation_id"]!.DeepClone(), ["status"] = "unavailable" }.ToJsonString());
        var end = await Outreach.RunAsync("result", flags, round => CommitComplete(round, "uncertain", "進捗未確認"));
        Expect(end["outcome"]?.ToString() == "uncertain", "unavailable conflated with quiet");

        flags["bot"] = "digest-advisor";
        flags["event"] = "missing-output";
        var missing = await ThrowsAsync(() => Outreach.RunAsync("start", flags,
            _ => Task.FromResult(new AgentRun(0, "", "", false))));
        Expect(missing.Code == "decision" && (await StartComplete("quiet", "unused"))["status"]?.ToString() == "decision_missing",
            "missing output did not leave an inspectable stop");
        flags["event"] = "budget-failure";
        flags["max-turns"] = "12";
        var failed = await ThrowsAsync(() => Outreach.RunAsync("start", flags,
            _ => Task.FromResult(new AgentRun(1, "partial", "budget reached", false))));
        Expect(failed.Code == "agent_failed" && (await StartComplete("quiet", "unused"))["status"]?.ToString() == "agent_failed",
            "failed evaluation lost its stopped state");
        flags.Remove("max-turns");

        flags["event"] = "history-race";
        var stale = await ThrowsAsync(() => Outreach.RunAsync("start", flags, async round =>
        {
            await fx.PushFileAsync("bots/x-post-watcher/history.md", "紹介済み https://example.org/item");
            return await CommitOps(round, "new", new JsonArray(Op("native-reply", new JsonObject { ["body"] = "N20261128-01 https://example.org/item" })));
        }));
        Expect(stale.Code == "premise_changed", "concurrent X history change allowed stale digest handoff");

        // Digest history.md missing initially -> created on first confirmed delivery!
        flags["event"] = "confirmed-missing-history";
        var sent = await StartOp("native-reply", new JsonObject { ["body"] = "N20261128-01 https://example.org/item" }, "new");
        File.WriteAllText(flags["result-file"], new JsonObject
        {
            ["operation_id"] = sent["operation_id"]!.DeepClone(),
            ["status"] = "succeeded",
            ["delivery_reference"] = "receipt-01"
        }.ToJsonString());
        await Outreach.RunAsync("result", flags);
        var history = await fx.ShowAsync("bots/digest-advisor/history.md");
        foreach (var field in new[] { "operation_id: " + sent["operation_id"], "delivery_reference: receipt-01",
            "confirmed_at_utc:", "targets: [\"N20261128-01\",\"https://example.org/item\"]", "body_json:" })
            Expect(history.Contains(field), "confirmed history missing " + field);

        // Gateway JSON completion parser distinguishes partial output, status=ok, and ok=false errors.
        Expect(!AgentAdapter.TryParseCompletedGatewayJson("{\"status\":\"ok\"", out _), "partial gateway json accepted");
        Expect(!AgentAdapter.TryParseCompletedGatewayJson("{\"other\":true}", out _), "non-envelope json accepted");
        Expect(AgentAdapter.TryParseCompletedGatewayJson("{\"status\":\"ok\",\"result\":{\"payloads\":[]}}", out var okTrue) && okTrue,
            "valid status=ok gateway json rejected");
        Expect(AgentAdapter.TryParseCompletedGatewayJson("{\"ok\":false,\"error\":{\"type\":\"cli_error\"}}", out var okFalse) && !okFalse,
            "ok=false gateway error treated as success");

        // openclaw-models.json agent+model resolution + persistent gateway_session_key across turns.
        File.WriteAllText(Path.Combine(fx.DataRoot, "openclaw-models.json"), new JsonObject
        {
            ["default_agent"] = "default-bot-agent",
            ["bots"] = new JsonObject
            {
                ["digest-advisor"] = new JsonObject
                {
                    ["agent"] = "custom-digest-agent",
                    ["model"] = "openai/gpt-custom"
                }
            }
        }.ToJsonString());
        flags["bot"] = "digest-advisor";
        flags["backend"] = "openclaw";
        flags["trigger"] = "chat";
        flags["event"] = "session-agent-test";
        var ocCaptureFlags = new Dictionary<string, string>(flags);
        var firstSession = "";
        var ocStep1 = await Outreach.RunAsync("start", ocCaptureFlags, async round =>
        {
            var ctx = TurnCtx(round);
            var env = await AgentAdapter.LaunchOpenClawAsync(ctx.Workspace, Path.Combine(round, "prompt.md"),
                $"agent:custom-digest-agent:bot-runtime:{ctx.EventId}", "custom-digest-agent", "openai/gpt-custom", 45,
                (start, _) =>
                {
                    Expect(start.WorkingDirectory == ctx.Workspace
                        && start.ArgumentList.Contains("--agent") && start.ArgumentList.Contains("custom-digest-agent")
                        && start.ArgumentList.Contains("--model") && start.ArgumentList.Contains("openai/gpt-custom")
                        && start.ArgumentList.Contains("--session-key"),
                        "unexpected OpenClaw invocation args");
                    return Task.FromResult(new AgentRun(0, "{}", "", false));
                });
            Expect(env.ExitCode == 0, "OpenClaw capture failed");
            firstSession = Outreach.InspectEvent(fx.DataRoot, fx.Remote, "main", "digest-advisor", "session-agent-test").GatewaySessionKey!;
            Expect(firstSession.StartsWith("agent:custom-digest-agent:bot-runtime:", StringComparison.Ordinal),
                "unexpected gateway_session_key: " + firstSession);
            return await CommitOps(round, "質問", new JsonArray(Op("notion-append", new JsonObject { ["body"] = "https://example.org/s" })));
        });
        File.WriteAllText(flags["result-file"], new JsonObject { ["operation_id"] = ocStep1["operation_id"]!.DeepClone(), ["status"] = "succeeded" }.ToJsonString());
        var secondSession = "";
        await Outreach.RunAsync("result", flags, round =>
        {
            secondSession = Outreach.InspectEvent(fx.DataRoot, fx.Remote, "main", "digest-advisor", "session-agent-test").GatewaySessionKey!;
            return CommitComplete(round, "quiet", "同一セッション完了");
        });
        Expect(firstSession == secondSession && !string.IsNullOrEmpty(firstSession), "persistent session key changed across turns");

        // Backend-first prompt content, capability_descriptions override, reference paths, and in-flight legacy recovery.
        flags.Remove("backend");
        flags["bot"] = "digest-advisor";
        flags["trigger"] = "chat";
        flags["event"] = "prompt-digest-check";
        var digestPromptPath = "";
        var unregisteredErr = await ThrowsAsync(() => Outreach.RunAsync("start", flags, round =>
        {
            digestPromptPath = Path.Combine(round, "prompt.md");
            return CommitOps(round, "旧能力", new JsonArray(Op("news-fetch", new JsonObject())));
        }));
        Expect(unregisteredErr.Code == "capability", "Outreach accepted unregistered capability");
        var digestPrompt = File.ReadAllText(digestPromptPath);
        Expect(!digestPrompt.Contains("news-fetch", StringComparison.Ordinal)
            && !digestPrompt.Contains("END_BODY", StringComparison.Ordinal)
            && !digestPrompt.Contains("ファイル操作は必ず上記のイベント専用 worktree", StringComparison.Ordinal)
            && !digestPrompt.Contains("参照・編集対象外", StringComparison.Ordinal),
            "digest prompt exposed retired format or over-restricted non-worktree file/tool operations");
        Expect(digestPrompt.Contains("notion-append", StringComparison.Ordinal)
            && digestPrompt.Contains("demo-digest", StringComparison.Ordinal)
            && digestPrompt.Contains("native-reply", StringComparison.Ordinal)
            && digestPrompt.Contains("外部ツール、Skill、ローカル CLI", StringComparison.Ordinal)
            && digestPrompt.Contains("native-reply は他操作と同時にまとめず", StringComparison.Ordinal)
            && digestPrompt.Contains("request-operations", StringComparison.Ordinal)
            && digestPrompt.Contains("complete", StringComparison.Ordinal),
            "digest prompt missing capability_descriptions override, unrestricted external tools note, or standalone native-reply contract");

        flags["bot"] = "task-advisor";
        flags["event"] = "prompt-task-check";
        await StartComplete("quiet", "確認");
        var taskPrompt = File.ReadAllText(Path.Combine(fx.DataRoot, "events", Outreach.ComputeEventId(fx.Remote, "main", "task-advisor", "prompt-task-check"), "agent", "round-1", "prompt.md"));
        Expect(taskPrompt.Contains("notion-fetch", StringComparison.Ordinal)
            && taskPrompt.Contains("代行のために他の方法を試す必要はない", StringComparison.Ordinal)
            && taskPrompt.Contains("notion-question", StringComparison.Ordinal),
            "task prompt missing optional Notion support");

        flags["bot"] = "x-post-watcher";
        flags["event"] = "prompt-x-check";
        await StartComplete("quiet", "確認");
        var xPrompt = File.ReadAllText(Path.Combine(fx.DataRoot, "events", Outreach.ComputeEventId(fx.Remote, "main", "x-post-watcher", "prompt-x-check"), "agent", "round-1", "prompt.md"));
        Expect(xPrompt.Contains("Xの投稿検索", StringComparison.Ordinal)
            && xPrompt.Contains("本人のXブックマーク読取", StringComparison.Ordinal)
            && xPrompt.Contains("本人のXいいね読取", StringComparison.Ordinal)
            && xPrompt.Contains("あなたの環境のツールや権限を限定しない", StringComparison.Ordinal),
            "x prompt missing source/operation distinction or free choice of search method");

        var refWorkspace = Path.Combine(fx.Root, "ref-check");
        Directory.CreateDirectory(Path.Combine(refWorkspace, "docs"));
        Directory.CreateDirectory(Path.Combine(refWorkspace, "bots", "digest-advisor"));
        Directory.CreateDirectory(Path.Combine(refWorkspace, "bots", "x-post-watcher"));
        Directory.CreateDirectory(Path.Combine(refWorkspace, "shared", "evidence"));
        File.WriteAllText(Path.Combine(refWorkspace, "docs", "recommendation-operation.md"), "legacy");
        File.WriteAllText(Path.Combine(refWorkspace, "bots", "digest-advisor", "introduction.md"), "intro");
        File.WriteAllText(Path.Combine(refWorkspace, "bots", "x-post-watcher", "introduction.md"), "intro");
        File.WriteAllText(Path.Combine(refWorkspace, "shared", "evidence", "note.md"), "note");
        File.WriteAllText(Path.Combine(refWorkspace, "shared", "evidence", "ignored.txt"), "skip");
        var digestRefs = fx.Catalog.ReferencePaths(fx.Catalog.GetBot("digest-advisor"), refWorkspace).ToArray();
        Expect(!digestRefs.Contains("docs/recommendation-operation.md"), "digest ReferencePaths leaked legacy doc");
        Expect(digestRefs.Contains("bots/digest-advisor/introduction.md") && digestRefs.Contains("shared/evidence/note.md") && !digestRefs.Contains("shared/evidence/ignored.txt"),
            "digest ReferencePaths did not filter files/extensions accurately");

        // Pre-cutover in-flight legacy operation must still complete via result + turn-commit re-judgment.
        flags["bot"] = "digest-advisor";
        flags["event"] = "inflight-legacy-fetch";
        var inflightId = Outreach.ComputeEventId(fx.Remote, "main", "digest-advisor", "inflight-legacy-fetch");
        var inflightDir = Path.Combine(fx.DataRoot, "events", inflightId);
        Directory.CreateDirectory(inflightDir);
        File.WriteAllText(Path.Combine(inflightDir, "input.txt"), "事前受付");
        var inflightState = new JsonObject
        {
            ["phase"] = "waiting",
            ["step"] = 1,
            ["turn"] = 1,
            ["bot_id"] = "digest-advisor",
            ["event_id"] = inflightId,
            ["catalog_path"] = fx.CatalogPath,
            ["trigger"] = "routine",
            ["backend"] = "openclaw",
            ["outcome"] = "operation",
            ["operation_id"] = $"{inflightId}-1",
            ["operation"] = new JsonObject
            {
                ["capability_id"] = "news-fetch",
                ["arguments"] = new JsonObject()
            }
        };
        File.WriteAllText(Path.Combine(inflightDir, "state.json"), JsonHelp.Write(inflightState));
        flags["result-file"] = Path.Combine(fx.Root, "inflight-receipt.json");
        File.WriteAllText(flags["result-file"], new JsonObject
        {
            ["operation_id"] = $"{inflightId}-1",
            ["status"] = "unavailable",
            ["body"] = "empty args"
        }.ToJsonString());
        var recoveredInflight = await Outreach.RunAsync("result", flags, round =>
            CommitComplete(round, "quiet", "別手段で十分確認し見送り"));
        Expect(recoveredInflight["status"]?.ToString() == "finished" && recoveredInflight["outcome"]?.ToString() == "quiet",
            "in-flight legacy fetch result recovery failed");

        // Argument validation rejects missing scoped arguments on notion-fetch and x-fetch.
        flags["bot"] = "task-advisor";
        flags["event"] = "outreach-notion-empty-args";
        var notionEmptyErr = await ThrowsAsync(() => StartOp("notion-fetch", new JsonObject(), "進捗読取"));
        Expect(notionEmptyErr.Code == "argument_required", "Outreach accepted empty notion-fetch arguments");

        flags["bot"] = "x-post-watcher";
        foreach (var (tag, args) in new (string, JsonObject)[]
        {
            ("empty", new JsonObject()),
            ("bad-kind", new JsonObject { ["kind"] = "invalid", ["query"] = "Codex" }),
            ("search-no-query", new JsonObject { ["kind"] = "search" }),
            ("bookmarks-no-range", new JsonObject { ["kind"] = "bookmarks" }),
            ("likes-no-range", new JsonObject { ["kind"] = "likes" })
        })
        {
            flags["event"] = "outreach-x-invalid-" + tag;
            var err = await ThrowsAsync(() => StartOp("x-fetch", args, "読取"));
            Expect(err.Code == "argument_required", "Outreach accepted invalid x-fetch: " + tag);
        }

        foreach (var (tag, args) in new (string, JsonObject)[]
        {
            ("search", new JsonObject { ["kind"] = "search", ["query"] = "Codex" }),
            ("bookmarks", new JsonObject { ["kind"] = "bookmarks", ["range"] = "直近20件" }),
            ("likes", new JsonObject { ["kind"] = "likes", ["range"] = "過去3日" })
        })
        {
            flags["event"] = "outreach-x-valid-" + tag;
            var validOutreach = await StartOp("x-fetch", args, "読取");
            Expect(validOutreach["status"]?.ToString() == "execute" && validOutreach["operation"]?["capability_id"]?.ToString() == "x-fetch",
                "Outreach rejected valid x-fetch: " + tag);
        }

        // Cross-path ExternalEffects dedup (direct record-effect <-> request-operations, and runtime unknown receipt <-> request-operations).
        const string appendBody = "記録例";
        flags["trigger"] = "chat";
        flags["bot"] = "x-post-watcher";
        flags["event"] = "append-unregistered";
        Expect((await ThrowsAsync(() => StartOp("notion-append", new JsonObject { ["body"] = appendBody }))).Code == "capability", "unregistered append accepted");
        flags["bot"] = "digest-advisor";
        flags["trigger"] = "routine";
        flags["event"] = "append-routine";
        Expect((await ThrowsAsync(() => StartOp("notion-append", new JsonObject { ["body"] = appendBody }))).Code == "capability", "routine append accepted");
        flags["trigger"] = "chat";
        flags["event"] = "append-empty";
        Expect((await ThrowsAsync(() => StartOp("notion-append", new JsonObject { ["body"] = " " }))).Code == "decision", "empty append accepted");

        flags["event"] = "append-chat";
        var handoff = await StartOp("notion-append", new JsonObject { ["body"] = appendBody }, "記録");
        Expect(handoff["status"]?.ToString() == "execute" && handoff["operation"]?["arguments"]?["body"]?.ToString() == appendBody,
            "chat append missing");

        flags["result-file"] = Path.Combine(fx.Root, "effect-result.json");
        void Receipt(JsonObject action, string status) => File.WriteAllText(flags["result-file"],
            new JsonObject { ["operation_id"] = action["operation_id"]!.DeepClone(), ["status"] = status }.ToJsonString());
        Receipt(handoff, "unknown");
        var independent = await Outreach.RunAsync("result", flags, async round =>
        {
            var dupErr = await ThrowsAsync(() => CommitOps(round, "重複試行",
                new JsonArray(Op("notion-append", new JsonObject { ["body"] = " " + appendBody + " " }))));
            Expect(dupErr.Code == "duplicate_effect", "unknown append allowed to queue again");
            return await CommitOps(round, "別記事",
                new JsonArray(Op("notion-append", new JsonObject { ["body"] = "https://example.org/b" })));
        });
        Expect(independent["operation"]?["capability_id"]?.ToString() == "notion-append", "independent op blocked after dedup");
        Receipt(independent, "succeeded");
        var finish = await Outreach.RunAsync("result", flags, async round =>
        {
            var saveDup = await ThrowsAsync(() => CommitOps(round, "再保存試行",
                new JsonArray(Op("notion-append", new JsonObject { ["body"] = "https://example.org/b" }))));
            Expect(saveDup.Code == "duplicate_effect", "succeeded notion-append allowed to queue again");
            return await CommitComplete(round, "updated", "既存結果");
        });
        Expect(Str(finish, "status") == "finished", "event did not finish after dedup rejection");

        // Direct record-effect blocks both repeat record-effect AND delegated request-operations!
        flags["event"] = "direct-then-delegated-dedup";
        var directDedup = await Outreach.RunAsync("start", flags, async round =>
        {
            // 直接保存は正規化した URL で照合する。代行は重複判定より前の能力検査で拒否する。
            var article = new JsonObject { ["url"] = "https://example.org/article" };
            await RecordEffect(round, "hatena-save", article, "succeeded", "bookmark-verified");
            var sameArticle = new JsonObject { ["url"] = "https://EXAMPLE.org:443/article" };
            var repeated = await ThrowsAsync(() => RecordEffect(round, "hatena-save", sameArticle, "succeeded", "repeat"));
            Expect(repeated.Code == "duplicate_effect", "duplicate article accepted");
            var delegated = await ThrowsAsync(() => CommitOps(round, "代行不可", new JsonArray(Op("hatena-save", article))));
            Expect(delegated.Code == "capability", "retired bookmark delegation accepted");
            await RecordEffect(round, "hatena-save", new JsonObject { ["url"] = "https://example.org/other" }, "unknown", "other");
            await RecordEffect(round, "notion-append", new JsonObject { ["body"] = appendBody }, "succeeded", "direct-verified-01");
            var repRecordErr = await ThrowsAsync(() => RecordEffect(round, "notion-append", new JsonObject { ["body"] = appendBody }, "succeeded", "dup"));
            Expect(repRecordErr.Code == "duplicate_effect", "duplicate record-effect succeeded");
            var delDupErr = await ThrowsAsync(() => CommitOps(round, "重複代行",
                new JsonArray(Op("notion-append", new JsonObject { ["body"] = appendBody }))));
            Expect(delDupErr.Code == "duplicate_effect", "delegated request-operations bypassed direct record-effect");
            return await CommitOps(round, "独立保存",
                new JsonArray(Op("notion-append", new JsonObject { ["body"] = "https://example.org/c" })));
        });
        Expect(directDedup["status"]?.ToString() == "execute"
            && directDedup["operation"]?["capability_id"]?.ToString() == "notion-append",
            "valid op blocked after direct record-effect dedup");
        Receipt(directDedup, "succeeded");
        var directEnd = await Outreach.RunAsync("result", flags, round =>
        {
            Expect(File.ReadAllText(Path.Combine(round, "prompt.md")).Contains("direct-verified-01"), "direct effect evidence lost in Turn 2");
            return CommitComplete(round, "updated", "直接記録済み");
        });
        Expect(Str(directEnd, "status") == "finished", "direct-then-delegated event did not finish");

        // Batching native-reply after write/read ops is rejected with decision; agent observes real result before replying.
        flags["bot"] = "digest-advisor";
        flags["trigger"] = "chat";
        flags["event"] = "batch-reply-rejected";
        var checkedAfterFail = false;
        var stepSaveOnly = await Outreach.RunAsync("start", flags, async round =>
        {
            var batchErr = await ThrowsAsync(() => CommitOps(round, "未確認のまま返信を試行", new JsonArray(
                Op("notion-append", new JsonObject { ["body"] = "https://example.org/batch-check" }),
                Op("native-reply", new JsonObject { ["body"] = "保存しました" }))));
            Expect(batchErr.Code == "decision", "expected decision rejection when batching native-reply");
            return await CommitOps(round, "先に保存のみ依頼", new JsonArray(
                Op("notion-append", new JsonObject { ["body"] = "https://example.org/batch-check" })));
        });
        Expect(stepSaveOnly["operation"]?["capability_id"]?.ToString() == "notion-append", "expected notion-append after batch rejection");
        Receipt(stepSaveOnly, "failed");
        var stepRealReply = await Outreach.RunAsync("result", flags, round =>
        {
            checkedAfterFail = true;
            var work = TurnCtx(round).Workspace;
            var resText = File.ReadAllText(Path.Combine(work, $"bots/digest-advisor/events/{Outreach.ComputeEventId(fx.Remote, "main", "digest-advisor", "batch-reply-rejected")}/result-1.json"));
            Expect(resText.Contains("\"failed\"", StringComparison.Ordinal), "Turn 2 missing failed status before reply");
            return CommitOps(round, "実結果を踏まえて失敗報告", new JsonArray(
                Op("native-reply", new JsonObject { ["body"] = "保存は失敗しました。" })));
        });
        Expect(checkedAfterFail && stepRealReply["operation"]?["capability_id"]?.ToString() == "native-reply",
            "failed write was not followed by result-aware reply");
        Receipt(stepRealReply, "prepared");
        Expect(Str(await Outreach.RunAsync("result", flags), "status") == "finished", "result-aware reply did not finish");

        // Local git commit in workspace: valid memory commits are published, forbidden commits fail, empty commits finish cleanly.
        flags["event"] = "local-commit-publish";
        var localCommitted = await Outreach.RunAsync("start", flags, async round =>
        {
            var work = TurnCtx(round).Workspace;
            var prof = Path.Combine(work, "shared", "profile.md");
            File.WriteAllText(prof, File.ReadAllText(prof) + "\n- agent-local-commit-edit\n");
            await GitProcess.RequiredAsync(work, "config", "user.name", "agent");
            await GitProcess.RequiredAsync(work, "config", "user.email", "agent@example.invalid");
            await GitProcess.RequiredAsync(work, "add", "shared/profile.md");
            await GitProcess.RequiredAsync(work, "commit", "-m", "agent committed memory edit");
            Expect(string.IsNullOrWhiteSpace(await GitProcess.RequiredAsync(work, "status", "--porcelain")),
                "expected clean status after local git commit");
            return await CommitComplete(round, "updated", "ローカルcommitした記憶を公開");
        });
        Expect(Str(localCommitted, "status") == "finished", "local commit memory edit did not finish");
        Expect((await fx.ShowAsync("shared/profile.md")).Contains("agent-local-commit-edit", StringComparison.Ordinal),
            "locally committed memory edit was dropped on publication");

        flags["event"] = "local-commit-forbidden";
        var forbiddenCommitErr = await ThrowsAsync(() => Outreach.RunAsync("start", flags, async round =>
        {
            var work = TurnCtx(round).Workspace;
            File.WriteAllText(Path.Combine(work, "unauthorized-commit.txt"), "bad");
            await GitProcess.RequiredAsync(work, "config", "user.name", "agent");
            await GitProcess.RequiredAsync(work, "config", "user.email", "agent@example.invalid");
            await GitProcess.RequiredAsync(work, "add", "unauthorized-commit.txt");
            await GitProcess.RequiredAsync(work, "commit", "-m", "forbidden file commit");
            return await CommitComplete(round, "quiet", "不正ローカルcommit");
        }));
        Expect(forbiddenCommitErr.Code == "memory_forbidden", "unauthorized local commit was allowed");

        flags["event"] = "local-commit-empty";
        var emptyCommitFin = await Outreach.RunAsync("start", flags, async round =>
        {
            var work = TurnCtx(round).Workspace;
            await GitProcess.RequiredAsync(work, "config", "user.name", "agent");
            await GitProcess.RequiredAsync(work, "config", "user.email", "agent@example.invalid");
            await GitProcess.RequiredAsync(work, "commit", "--allow-empty", "-m", "empty no-op commit");
            return await CommitComplete(round, "quiet", "空commitでも変更なしなら正常終了");
        });
        Expect(Str(emptyCommitFin, "status") == "finished" && Str(emptyCommitFin, "outcome") == "quiet",
            "empty local commit without file changes should finish quiet");

        // Trailing-newline-only edit is preserved even when hunks are empty (including concurrent edits).
        await fx.PushFileAsync("bots/digest-advisor/state.md", "# digest\n行1");
        var (nlHunks, nlTrailing) = WorkspaceMemoryDiff.Extract("# digest\n行1", "# digest\n行1\n");
        Expect(nlHunks.Count == 0 && nlTrailing, "expected trailing-newline-only extract");
        Expect(WorkspaceMemoryDiff.Apply("# digest\n並行行\n行1", nlHunks, nlTrailing) == "# digest\n並行行\n行1\n",
            "trailing-newline-only edit was discarded in WorkspaceMemoryDiff.Apply");
        var (nlRemHunks, nlRemTrailing) = WorkspaceMemoryDiff.Extract("# digest\n行1\n", "# digest\n行1");
        Expect(nlRemHunks.Count == 0 && !nlRemTrailing && WorkspaceMemoryDiff.Apply("# digest\n並行行\n行1\n", nlRemHunks, nlRemTrailing) == "# digest\n並行行\n行1",
            "trailing-newline-only removal was discarded in WorkspaceMemoryDiff.Apply");
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public string Root { get; }
        public string Remote { get; }
        public string DataRoot { get; }
        public string CatalogPath { get; }
        public BotCatalog Catalog { get; }
        public RuntimeHost Host { get; }
        public string NamespaceName => "live";

        private Fixture(string root, string remote, string dataRoot, string catalogPath, BotCatalog catalog, RuntimeHost host)
        {
            Root = root;
            Remote = remote;
            DataRoot = dataRoot;
            CatalogPath = catalogPath;
            Catalog = catalog;
            Host = host;
        }

        public static async Task<Fixture> CreateAsync(string name, bool withSubmoduleGitlink = false)
        {
            Console.Error.WriteLine("self-test " + name);
            var root = Path.Combine(Path.GetTempPath(), "bot-runtime-" + name + "-" + Guid.NewGuid().ToString("N")[..8]);
            var remote = Path.Combine(root, "remote.git");
            var seed = Path.Combine(root, "seed");
            var data = Path.Combine(root, "data");
            var catalogPath = Path.Combine(root, "catalog.json");
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(catalogPath, SampleCatalogJson(), Utf8);
            var catalog = BotCatalog.Load(catalogPath);
            await GitProcess.RequiredAsync(root, "init", "--bare", "-b", "main", remote);
            Directory.CreateDirectory(seed);
            await GitProcess.RequiredAsync(seed, "init", "-b", "main");
            await WriteSeedAsync(seed);
            var filesToAdd = new List<string>
            {
                ".gitattributes",
                "bots/task-advisor/external-memory/progress.md",
                "shared/profile.md",
                "bots/digest-advisor/state.md",
                "bots/x-post-watcher/state.md"
            };
            if (withSubmoduleGitlink)
            {
                await WriteAsync(seed, ".gitmodules", "[submodule \"harness\"]\n\tpath = harness\n\turl = https://example.com/harness.git\n");
                filesToAdd.Add(".gitmodules");
            }
            await GitProcess.RequiredAsync(seed, new[] { "add", "--" }.Concat(filesToAdd).ToArray());
            if (withSubmoduleGitlink)
            {
                await GitProcess.RequiredAsync(seed, "update-index", "--add", "--cacheinfo", "160000,1111111111111111111111111111111111111111,harness");
            }
            await GitProcess.RequiredAsync(seed, "commit", "-m", "seed");
            await GitProcess.RequiredAsync(seed, "remote", "add", "origin", remote);
            await GitProcess.RequiredAsync(seed, "push", "-u", "origin", "main");
            await AssertShowMatchesAsync(remote, "shared/profile.md");
            return new Fixture(root, remote, data, catalogPath, catalog, new RuntimeHost(catalog, data, remote, "main"));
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
                  "capabilities": ["notion-question", "notion-fetch", "native-reply"],
                  "reference_files": ["bots/task-advisor/state.md", "bots/task-advisor/notes.md"]
                },
                {
                  "bot_id": "digest-advisor",
                  "outreach": true,
                  "allow_dot_exchange": true,
                  "resources": ["shared-profile", "digest-state"],
                  "capabilities": ["notion-append", "native-reply"],
                  "capability_descriptions": {
                    "notion-append": "記録先「demo-digest」への追記。"
                  },
                  "peer_bots": ["x-post-watcher"],
                  "reference_files": ["bots/digest-advisor/introduction.md"],
                  "reference_directories": [
                    { "path": "shared/evidence", "extensions": [".md"] }
                  ]
                },
                {
                  "bot_id": "x-post-watcher",
                  "outreach": true,
                  "allow_dot_exchange": false,
                  "resources": ["shared-profile", "watcher-state"],
                  "capabilities": ["x-fetch", "native-reply"],
                  "peer_bots": ["digest-advisor"],
                  "reference_files": ["bots/x-post-watcher/introduction.md"],
                  "reference_directories": [
                    { "path": "shared/evidence", "extensions": [".md"] }
                  ]
                }
              ]
            }
            """;

        public AcceptRequest Request(string bot, string environment, string scope, string kind, string text, string source, string? capability) =>
            new(bot, NamespaceName, environment, scope, kind, source, text, "manual", capability);

        public Task<JsonObject> AcceptAsync(string bot, string environment, string scope, string text, string source) =>
            Host.AcceptAsync(Request(bot, environment, scope, "message", text, source, null));

        public async Task<Driven> DriveToExecuteAsync(string bot, string text, string source, params (string Key, string Capability, JsonObject Arguments)[] operations)
        {
            var scope = bot == "task-advisor" ? "room" : "thread";
            var accepted = await AcceptAsync(bot, "production", scope, text, source);
            var action = await Host.SubmitDecisionAsync(Str(accepted, "intake_id"), Decision(accepted, "complete", [], operations));
            Expect(Kind(action) == "execute_operation" || Kind(action) == "present_native_reply", "drive did not publish a handoff: " + action.ToJsonString());
            return new Driven(Str(accepted, "intake_id"), action);
        }

        public async Task<Driven> DriveToExecuteAsync(string bot, string text, string source, (string Key, string Capability, string Before, string After) memory, params (string Key, string Capability, JsonObject Arguments)[] operations)
        {
            var accepted = await AcceptAsync(bot, "production", "thread", text, source);
            var action = await Host.SubmitDecisionAsync(Str(accepted, "intake_id"), Decision(accepted, "complete", [Update(memory.Capability, memory.Before, memory.After)], operations));
            Expect(Kind(action) == "execute_operation", "drive with memory did not hand off: " + action.ToJsonString());
            return new Driven(Str(accepted, "intake_id"), action);
        }

        public Task<JsonObject> ResultAsync(string intakeId, JsonObject action, string status, string body) =>
            Host.ReturnResultAsync(intakeId, Str(action, "operation_id"), ResultJson(action, status, body, NamespaceName, "production"));

        public Task<int> CommitCountAsync() => CountAsync(Remote);

        public async Task<string> ShowAsync(string relative)
        {
            var result = await GitProcess.RunAsync(Remote, "show", "main:" + relative);
            if (result.Code != 0) throw new InvalidOperationException(result.Stdout + result.Stderr);
            return result.Stdout;
        }

        public async Task<string> PushFileAsync(string relative, string content)
        {
            var side = Path.Combine(Root, "side-" + Guid.NewGuid().ToString("N")[..8]);
            await GitProcess.RequiredAsync(Root, "clone", Remote, side);
            var path = Path.Combine(side, relative.Replace('/', Path.DirectorySeparatorChar));
            if (content.Length == 0)
            {
                if (File.Exists(path)) File.Delete(path);
                await GitProcess.RequiredAsync(side, "add", "-u", "--", relative);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, content.Replace("\r\n", "\n", StringComparison.Ordinal), Utf8);
                await GitProcess.RequiredAsync(side, "add", "--", relative);
            }
            await GitProcess.RequiredAsync(side, "commit", "-m", "side " + relative);
            await GitProcess.RequiredAsync(side, "push", "origin", "HEAD:refs/heads/main");
            return await GitProcess.RequiredAsync(side, "rev-parse", "HEAD");
        }

        public void InstallFailOnceHook()
        {
            var path = Path.Combine(Remote, "hooks", "pre-receive");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var script = "#!/bin/sh\nif [ -f \"$GIT_DIR/fail-once\" ]; then\n  rm -f \"$GIT_DIR/fail-once\"\n  echo injected publication failure >&2\n  exit 1\nfi\nexit 0\n";
            File.WriteAllText(path, script, Utf8);
        }

        public IntakeState Load(string intakeId) =>
            IntakeState.FromJson(JsonHelp.ParseObject(File.ReadAllText(Path.Combine(DataRoot, "intakes", intakeId + ".json"), Utf8)));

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

        private static async Task WriteSeedAsync(string seed)
        {
            await File.WriteAllTextAsync(Path.Combine(seed, ".gitattributes"), "* -text\n", Utf8);
            await WriteAsync(seed, "bots/task-advisor/external-memory/progress.md", "# task\n回答済み: 済\n未回答: 未回答印\n");
            await WriteAsync(seed, "shared/profile.md", "# profile\n関心: 安定\n");
            await WriteAsync(seed, "bots/digest-advisor/state.md", "# digest\n");
            await WriteAsync(seed, "bots/x-post-watcher/state.md", "# x\n");
        }

        private static async Task WriteAsync(string root, string relative, string content)
        {
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content, Utf8);
        }

        private static async Task AssertShowMatchesAsync(string remote, string relative)
        {
            var result = await GitProcess.RunAsync(remote, "show", "main:" + relative);
            var expected = "# profile\n関心: 安定\n";
            if (result.Code != 0 || result.Stdout != expected)
                throw new InvalidOperationException("git show bytes differ from the seeded file. stdout=" + Convert.ToHexString(Utf8.GetBytes(result.Stdout)) + " expected=" + Convert.ToHexString(Utf8.GetBytes(expected)) + " stderr=" + result.Stderr);
        }

        private static async Task<int> CountAsync(string remote) =>
            int.Parse(await GitProcess.RequiredAsync(remote, "rev-list", "--count", "main"));
    }

    private sealed record Driven(string IntakeId, JsonObject Action);
}
