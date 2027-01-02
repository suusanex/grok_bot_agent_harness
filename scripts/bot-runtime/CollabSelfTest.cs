using System.Text;
using System.Text.Json.Nodes;

namespace BotRuntime;

// 直接協働ハーネス(Collab)と宣言的能力カタログの隔離自己試験。実モデル・実Botは使わない。
static class CollabSelfTest
{
    private static readonly UTF8Encoding Utf8 = new(false);

    public static async Task RunAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "collab-self-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            await TestDeclarativeCatalogAsync(tempRoot);
            await TestInitialUsageLimitFallbackAndStickinessAsync(tempRoot);
            await TestUsageLimitHandoffAfterResultsAsync(tempRoot);
            await TestFallbackStopsAsync(tempRoot);
            await TestBlockedHandoffAsync(tempRoot);
            await TestTurnCommittedWinsOverFailureAsync(tempRoot);
            await TestDeliveryOutcomeSeparationAndLedgerAsync(tempRoot);
            await TestRecordSyncFailureHandlingAsync(tempRoot);
            await TestStatusResultCorrelationAndRepeatedWritesAsync(tempRoot);
            await TestPreparedToConfirmedAndPreparingRecoveryAsync(tempRoot);
            await TestHelpInterfacesAsync();
        }
        finally
        {
            DeleteRobust(tempRoot);
        }
    }

    private static async Task TestDeclarativeCatalogAsync(string root)
    {
        var catPath = Path.Combine(root, "decl-catalog.json");
        await File.WriteAllTextAsync(catPath, """
            {
              "capabilities": [
                {
                  "capability_id": "custom-search",
                  "effect": "read",
                  "description": "Custom search read operation",
                  "required_arguments": ["kind"],
                  "enum_arguments": { "kind": ["search", "list"] },
                  "conditional_required_arguments": [
                    { "argument": "kind", "values": ["search"], "required_arguments": ["query"] },
                    { "argument": "kind", "values": ["list"], "required_arguments": ["range"] }
                  ]
                },
                {
                  "capability_id": "custom-append",
                  "effect": "write",
                  "description": "Chat-only append",
                  "required_arguments": ["body"],
                  "allowed_arguments": ["body"],
                  "allowed_triggers": ["chat"],
                  "dedup_arguments": ["body"]
                },
                {
                  "capability_id": "custom-reply",
                  "effect": "reply",
                  "description": "Reply to user",
                  "required_arguments": ["body"]
                }
              ],
              "resources": [
                { "resource_id": "mem", "path": "bots/demo/state.md", "writers": ["demo"] }
              ],
              "bots": [
                {
                  "bot_id": "demo",
                  "outreach": true,
                  "resources": ["mem"],
                  "capabilities": ["custom-search", "custom-append", "custom-reply"]
                }
              ]
            }
            """, Utf8);

        var catalog = BotCatalog.Load(catPath);
        Expect(catalog.UsesCustomCapabilities, "expected custom capabilities flag");
        var bot = catalog.GetBot("demo");
        Expect(!bot.AllowedCapabilities(catalog, "routine").Contains("custom-append"), "allowed_triggers should block custom-append in routine");
        Expect(bot.AllowedCapabilities(catalog, "chat").Contains("custom-append"), "allowed_triggers should allow custom-append in chat");

        var searchDef = catalog.GetDeclaredCapability("custom-search");
        BotCatalog.ValidateArguments(searchDef, new JsonObject { ["kind"] = "search", ["query"] = "ai" });
        await ExpectThrowsAsync("argument_required", () =>
        {
            BotCatalog.ValidateArguments(searchDef, new JsonObject { ["kind"] = "search" });
            return Task.CompletedTask;
        });
        await ExpectThrowsAsync("argument_required", () =>
        {
            BotCatalog.ValidateArguments(searchDef, new JsonObject { ["kind"] = "unknown" });
            return Task.CompletedTask;
        });

        var appendDef = catalog.GetDeclaredCapability("custom-append");
        await ExpectThrowsAsync("argument_required", () =>
        {
            BotCatalog.ValidateArguments(appendDef, new JsonObject { ["body"] = "ok", ["extra"] = "no" });
            return Task.CompletedTask;
        });

        // allowed_arguments: []（空配列）は全引数を拒否する。
        var emptyAllowedCap = new CapabilityDefinition(
            "no-args-write",
            CapabilityEffect.Write,
            [],
            "Accepts no arguments",
            AllowedArguments: []);
        await ExpectThrowsAsync("argument_required", () =>
        {
            BotCatalog.ValidateArguments(emptyAllowedCap, new JsonObject { ["unexpected"] = "value" });
            return Task.CompletedTask;
        });
        BotCatalog.ValidateArguments(emptyAllowedCap, new JsonObject());
    }

    private static async Task TestInitialUsageLimitFallbackAndStickinessAsync(string root)
    {
        var (catalog, config, dataRoot, inputPath) = await SetupSimpleEnvAsync(root, "fallback-ok");
        var seenAgents = new List<string>();
        var seenSessions = new List<string?>();

        async Task<FacadeRunOutcome> Runner(FacadeRunInput input, CancellationToken _)
        {
            seenAgents.Add(input.Target.Agent);
            seenSessions.Add(input.SessionId);
            if (input.Target.Agent == "codex")
            {
                return Failed("usage_limit", "You have hit your usage limit.");
            }
            var (eventId, token) = ReadActiveTurn(dataRoot, "demo", "ev-fallback-1");
            if (seenAgents.Count == 2)
            {
                var opsFile = WriteOps(dataRoot, eventId, new JsonArray(new JsonObject
                {
                    ["capability_id"] = "demo-fetch",
                    ["arguments"] = new JsonObject { ["target"] = "section-1" }
                }));
                await Collab.RunAgentAsync(new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["data-root"] = dataRoot,
                    ["event-id"] = eventId,
                    ["turn-token"] = token,
                    ["reason"] = "Need source detail",
                    ["operations-file"] = opsFile
                }, "request-operations", catalog);
                return Completed("copilot-sess-1");
            }
            await Collab.RunAgentAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["data-root"] = dataRoot,
                ["event-id"] = eventId,
                ["turn-token"] = token,
                ["outcome"] = "quiet",
                ["reason"] = "Nothing worth sending",
                ["record-status"] = "not_applicable"
            }, "complete", catalog);
            return Completed("copilot-sess-1");
        }

        var startResp = await Collab.RunBotAsync(BotFlags(dataRoot, "demo", "ev-fallback-1", "routine", inputPath), "start", Runner, catalog, config);
        Expect(Str(startResp, "status") == "execute", "expected execute after fallback to secondary");
        Expect(Str(startResp["execution"]?["selected"] as JsonObject, "role") == "secondary", "expected secondary role");
        Expect(startResp["execution"]?["fallback"]?["switched"]?.GetValue<bool>() == true, "expected fallback.switched=true");

        var opId = Str(startResp, "operation_id")!;
        var resFile = Path.Combine(root, "fallback-res.json");
        await File.WriteAllTextAsync(resFile, new JsonObject
        {
            ["operation_id"] = opId,
            ["status"] = "succeeded",
            ["body"] = "fetched content"
        }.ToJsonString(), Utf8);

        var finalResp = await Collab.RunBotAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["data-root"] = dataRoot,
            ["bot"] = "demo",
            ["event"] = "ev-fallback-1",
            ["result-file"] = resFile
        }, "result", Runner, catalog, config);
        Expect(Str(finalResp, "status") == "finished" && Str(finalResp, "outcome") == "quiet", "expected finished quiet on turn 2");
        Expect(seenAgents.SequenceEqual(["codex", "github-copilot", "github-copilot"]), "turn 2 must stay pinned to secondary");
        Expect(seenSessions[2] == "copilot-sess-1", "turn 2 must reuse secondary session id");

        // 次の独立したイベントは再び primary (codex) から始まる。
        await Collab.RunBotAsync(BotFlags(dataRoot, "demo", "ev-fallback-next", "routine", inputPath), "start", (input, _) =>
        {
            Expect(input.Target.Agent == "codex", "next independent event must start from primary");
            var (eventId, token) = ReadActiveTurn(dataRoot, "demo", "ev-fallback-next");
            return Collab.RunAgentAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["data-root"] = dataRoot,
                ["event-id"] = eventId,
                ["turn-token"] = token,
                ["outcome"] = "quiet",
                ["reason"] = "Next event ok"
            }, "complete", catalog).ContinueWith(_ => Completed("codex-sess-next"));
        }, catalog, config);
    }

    private static async Task TestUsageLimitHandoffAfterResultsAsync(string root)
    {
        var (catalog, config, dataRoot, inputPath) = await SetupSimpleEnvAsync(root, "handoff-after-results");
        const string ev = "ev-handoff";
        var eventId = Collab.ComputeEventId("demo", ev);
        var eventDir = Path.Combine(dataRoot, "events", eventId);
        var attempts = new List<FacadeRunInput>();
        var seenTokens = new List<string>();
        string? firstOperationId = null;
        string? firstRequestFile = null;
        string? savedReceiptFile = null;

        async Task<FacadeRunOutcome> Runner(FacadeRunInput input, CancellationToken _)
        {
            attempts.Add(input);
            var (_, token) = ReadActiveTurn(dataRoot, "demo", ev);
            seenTokens.Add(token);
            switch (attempts.Count)
            {
                case 1:
                    firstRequestFile = await RequestOpsAsync(catalog, dataRoot, eventId, token, Operation("demo-fetch", "target", "initial source"));
                    return Completed("codex-session");
                case 2:
                    await File.WriteAllTextAsync(Path.Combine(input.WorkingDirectory, "prior-work.txt"), "unfinished draft", Utf8);
                    await Collab.RunAgentAsync(new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["data-root"] = dataRoot, ["event-id"] = eventId, ["turn-token"] = token,
                        ["kind"] = "external-write", ["status"] = "unknown", ["evidence"] = "prior-effect-marker"
                    }, "record-effect", catalog);
                    return Failed("usage_limit", "Limit during continuation", "codex-session");
                case 3:
                    Expect(input.WorkingDirectory == attempts[1].WorkingDirectory
                        && await File.ReadAllTextAsync(Path.Combine(input.WorkingDirectory, "prior-work.txt"), Utf8) == "unfinished draft",
                        "secondary must see the prior workspace and changes");
                    Expect(await File.ReadAllTextAsync(Path.Combine(eventDir, "input.txt"), Utf8) == await File.ReadAllTextAsync(inputPath, Utf8),
                        "secondary must retain the original intake");
                    Expect((await File.ReadAllTextAsync(firstRequestFile!, Utf8)).Contains("initial source", StringComparison.Ordinal),
                        "secondary must retain the previous operation request");
                    savedReceiptFile = Directory.GetFiles(Path.Combine(eventDir, "results"), "result-*.json").Single();
                    var receipt = JsonHelp.ParseObject(await File.ReadAllTextAsync(savedReceiptFile, Utf8));
                    Expect(Str(receipt, "operation_id") == firstOperationId && Str(receipt, "body") == "initial result",
                        "secondary must see the original correlated result");
                    var state = JsonHelp.ParseObject(await File.ReadAllTextAsync(Path.Combine(eventDir, "state.json"), Utf8));
                    Expect(state["effects"]!.AsArray().OfType<JsonObject>().Any(effect =>
                            Str(effect, "status") == "unknown" && Str(effect, "evidence") == "prior-effect-marker"),
                        "secondary must see recorded effects, including unknown outcomes");
                    Expect(input.Prompt.Contains("demo-fetch", StringComparison.Ordinal)
                        && input.Prompt.Contains(Path.GetFileName(savedReceiptFile), StringComparison.Ordinal)
                        && input.Prompt.Contains("利用上限", StringComparison.Ordinal),
                        "fresh secondary prompt must expose capabilities, results and handoff context");
                    await RequestOpsAsync(catalog, dataRoot, eventId, token, Operation("demo-fetch", "target", "remaining source"));
                    return Completed("copilot-session");
                case 4:
                    await CompleteQuietlyAsync(catalog, dataRoot, eventId, token);
                    return Completed("copilot-session");
                default:
                    throw new InvalidOperationException("Unexpected extra backend attempt.");
            }
        }

        var start = await Collab.RunBotAsync(BotFlags(dataRoot, "demo", ev, "routine", inputPath), "start", Runner, catalog, config);
        Expect(Str(start, "status") == "execute", "initial primary should dispatch the first operation");
        firstOperationId = Str(start, "operation_id")!;
        var first = await SubmitResultAsync(root, dataRoot, ev, firstOperationId, "initial result", Runner, catalog, config);
        Expect(Str(first, "status") == "execute" && first["execution"]?["fallback"]?["switched"]?.GetValue<bool>() == true,
            "continuation usage limit must switch and dispatch only the remaining operation");
        var nextOp = Str(first, "operation_id")!;
        Expect(nextOp != firstOperationId, "remaining operation must have a new ID");
        var final = await SubmitResultAsync(root, dataRoot, ev, nextOp, "remaining result", Runner, catalog, config);
        Expect(Str(final, "status") == "finished" && Str(final, "outcome") == "quiet", "secondary should finish the original event");
        Expect(attempts.Select(a => a.Target.Agent).SequenceEqual(["codex", "codex", "github-copilot", "github-copilot"]),
            "only the primary usage-limit attempt should switch");
        Expect(attempts.Select(a => a.SessionId).SequenceEqual([null, "codex-session", null, "copilot-session"]),
            "handoff must not pass the primary session to the secondary and must reuse the secondary session afterward");
        Expect(seenTokens.Distinct(StringComparer.Ordinal).Count() == attempts.Count, "every attempt must get a fresh turn token");
        var retainedReceipt = JsonHelp.ParseObject(await File.ReadAllTextAsync(savedReceiptFile!, Utf8));
        Expect(Str(retainedReceipt, "operation_id") == firstOperationId && Str(retainedReceipt, "body") == "initial result",
            "continuing on secondary must not overwrite the primary's original result");
    }

    private static async Task TestBlockedHandoffAsync(string root)
    {
        var (catalog, config, dataRoot, inputPath) = await SetupSimpleEnvAsync(root, "blocked-handoff");
        const string reason = "Write outcome unknown; confirm the destination before retrying.";
        foreach (var (ev, outcome, recordStatus) in new[]
        {
            ("ev-blocked", "blocked", "not_applicable"),
            ("ev-blocked-sync-failed", "blocked", "failed"),
            ("ev-uncertain", "uncertain", "not_applicable"),
        })
        {
            var flags = BotFlags(dataRoot, "demo", ev, "routine", inputPath);
            var attempts = new List<string>();
            var resp = await Collab.RunBotAsync(flags, "start", async (input, _) =>
            {
                attempts.Add(input.Target.Agent);
                if (input.Target.Agent == "codex")
                    return Failed("usage_limit", "Limit before recording the attempted write");

                Expect(input.Prompt.Contains("--outcome blocked", StringComparison.Ordinal),
                    "handoff prompt must explain how to stop and report");
                var (eventId, token) = ReadActiveTurn(dataRoot, "demo", ev);
                await Collab.RunAgentAsync(new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["data-root"] = dataRoot, ["event-id"] = eventId, ["turn-token"] = token,
                    ["outcome"] = outcome, ["reason"] = reason, ["record-status"] = recordStatus
                }, "complete", catalog);
                return Completed("copilot-session");
            }, catalog, config);

            Expect(attempts.SequenceEqual(["codex", "github-copilot"]), "expected one handoff and no retry");
            Expect(Str(resp, "outcome") == outcome, "completion must preserve the submitted outcome");
            if (outcome == "blocked")
            {
                var stop = resp["stop"] as JsonObject;
                Expect(Str(resp, "status") == "stopped" && Str(stop, "reason_code") == "agent_blocked"
                    && Str(stop, "cause") == reason && stop?["is_usage_limit"]?.GetValue<bool>() == false,
                    "blocked handoff must return a reportable stop with the agent's reason, not a usage failure");
                Expect(Str(stop?["confirmation_status"] as JsonObject, "external_operations") == "unknown"
                    && Str(stop?["confirmation_status"] as JsonObject, "record_sync") == recordStatus,
                    "the stop must preserve uncertainty and expose sync status");
                var repeat = await Collab.RunBotAsync(flags, "start", (_, _) => throw new InvalidOperationException("Blocked judgment must not restart"), catalog, config);
                Expect(JsonNode.DeepEquals(repeat["stop"], stop), "repeated start must return the saved stop");
            }
            else
            {
                Expect(Str(resp, "status") == "finished" && resp["stop"] is null,
                    "ordinary uncertainty must still finish without a stop report");
            }
        }
        var pendingPath = Path.Combine(dataRoot, "pending-records", "demo.jsonl");
        Expect(File.ReadAllLines(pendingPath).Length == 1, "blocked with failed sync must retain its pending record");
    }

    private static async Task TestFallbackStopsAsync(string root)
    {
        var (catalog, config, dataRoot, inputPath) = await SetupSimpleEnvAsync(root, "fallback-stops");
        foreach (var (ev, outcome, expectedReason) in new[]
        {
            ("ev-429", Failed("non_zero_exit", "HTTP 429 Too Many Requests"), "non_zero_exit"),
            ("ev-untyped", Failed(null, "You have hit your usage limit."), "agent_failed"),
            ("ev-timed-out", Failed(null, "Termination not established") with { Status = "timed_out" }, "timeout"),
        })
        {
            var calls = new List<string>();
            var response = await Collab.RunBotAsync(BotFlags(dataRoot, "demo", ev, "routine", inputPath), "start", (input, _) =>
            {
                calls.Add(input.Target.Agent);
                return Task.FromResult(outcome);
            }, catalog, config);
            Expect(Str(response, "status") == "stopped" && Str(response["stop"] as JsonObject, "reason_code") == expectedReason
                && response["stop"]?["is_usage_limit"]?.GetValue<bool>() == false, $"expected a reported non-usage stop for {ev}");
            Expect(calls.SequenceEqual(["codex"]), $"must not switch for {ev}");
        }

        const string interrupted = "ev-interrupted";
        var flags = BotFlags(dataRoot, "demo", interrupted, "routine", inputPath);
        // Cancellation of the wait is not confirmation that the primary has exited.
        var cancelled = await Collab.RunBotAsync(flags, "start", (input, _) =>
        {
            Expect(input.Target.Agent == "codex", "must not switch on cancellation of the wait");
            return ObserveThenCancelAsync();
        }, catalog, config);
        async Task<FacadeRunOutcome> ObserveThenCancelAsync()
        {
            var observed = await Collab.RunBotAsync(flags, "start",
                (_, _) => throw new InvalidOperationException("A retry must not start another agent"), catalog, config);
            Expect(Str(observed, "status") == "judging", "a retry must not stop a live judgment");
            throw new OperationCanceledException();
        }
        Expect(Str(cancelled, "status") == "stopped" && Str(cancelled["stop"] as JsonObject, "reason_code") == "cancelled"
            && Str(cancelled["stop"]?["confirmation_status"] as JsonObject, "external_operations") == "unknown",
            "unconfirmed termination must stop coordination without claiming external operations are known");
        var resume = await Collab.RunBotAsync(flags, "start", (_, _) => throw new InvalidOperationException("Must not start a replacement"), catalog, config);
        Expect(Str(resume, "status") == "stopped", "unconfirmed termination must stay stopped on repeated start");

        var seen = new List<string>();
        const string secondaryFails = "ev-secondary-fails";
        var secondaryStop = await Collab.RunBotAsync(BotFlags(dataRoot, "demo", secondaryFails, "routine", inputPath), "start", async (input, _) =>
        {
            seen.Add(input.Target.Agent);
            if (input.Target.Agent == "codex")
            {
                var (eventId, token) = ReadActiveTurn(dataRoot, "demo", secondaryFails);
                await Collab.RunAgentAsync(new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["data-root"] = dataRoot, ["event-id"] = eventId, ["turn-token"] = token,
                    ["kind"] = "external-write", ["status"] = "unknown", ["evidence"] = "pending confirmation"
                }, "record-effect", catalog);
                return Failed("usage_limit", "Primary usage limit");
            }
            return Failed("usage_limit", "Secondary usage limit");
        }, catalog, config);
        var stop = secondaryStop["stop"] as JsonObject;
        Expect(seen.SequenceEqual(["codex", "github-copilot"]), "secondary usage limit must not launch another agent");
        Expect(Str(secondaryStop, "status") == "stopped" && Str(stop, "reason_code") == "usage_limit"
            && Str(stop, "cause") == "Secondary usage limit"
            && Str(stop?["confirmation_status"] as JsonObject, "external_operations") == "unknown",
            "secondary failure must report its cause and preserve the unknown effect status");
        var reported = await Collab.RunBotAsync(EventFlags(dataRoot, secondaryFails), "status", catalog: catalog, config: config);
        Expect(Str(reported, "status") == "stopped" && Str(reported["stop"] as JsonObject, "cause") == "Secondary usage limit",
            "stop report must remain available without acquiring an execution right");
    }

    private static async Task TestTurnCommittedWinsOverFailureAsync(string root)
    {
        var (catalog, config, dataRoot, inputPath) = await SetupSimpleEnvAsync(root, "committed-wins");
        var attempts = new List<string>();
        var resp = await Collab.RunBotAsync(BotFlags(dataRoot, "demo", "ev-commit-win", "routine", inputPath), "start", async (input, _) =>
        {
            attempts.Add(input.Target.Agent);
            var (eventId, token) = ReadActiveTurn(dataRoot, "demo", "ev-commit-win");
            await Collab.RunAgentAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["data-root"] = dataRoot,
                ["event-id"] = eventId,
                ["turn-token"] = token,
                ["outcome"] = "quiet",
                ["reason"] = "Already decided before exit failure"
            }, "complete", catalog);
            return Failed("usage_limit", "Exited with limit after committing");
        }, catalog, config);
        Expect(Str(resp, "status") == "finished" && Str(resp, "outcome") == "quiet",
            "committed decision must win over CLI failure");
        Expect(attempts.SequenceEqual(["codex"]), "committed decision must not trigger fallback");
    }

    private static async Task TestDeliveryOutcomeSeparationAndLedgerAsync(string root)
    {
        var (catalog, config, dataRoot, inputPath) = await SetupSimpleEnvAsync(root, "delivery-sep");
        foreach (var (evKey, replyStatus, deliveryRef, expectedRespStatus, expectedDeliveryStatus, expectLedgerEntry) in new (string, string, string?, string, string, bool)[]
        {
            ("ev-del-ok", "succeeded", "msg-100", "finished", "confirmed", true),
            ("ev-del-prep", "prepared", null, "finished", "prepared", true),
            ("ev-del-fail", "failed", null, "stopped", "failed", false),
            ("ev-del-unknown", "unknown", null, "stopped", "unknown", false),
        })
        {
            var start = await Collab.RunBotAsync(BotFlags(dataRoot, "demo", evKey, "routine", inputPath), "start", async (_, _) =>
            {
                var (eventId, token) = ReadActiveTurn(dataRoot, "demo", evKey);
                var opsFile = WriteOps(dataRoot, eventId, new JsonArray(new JsonObject
                {
                    ["capability_id"] = "demo-reply",
                    ["arguments"] = new JsonObject { ["body"] = "Hello " + evKey }
                }));
                await Collab.RunAgentAsync(new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["data-root"] = dataRoot,
                    ["event-id"] = eventId,
                    ["turn-token"] = token,
                    ["reason"] = "Send notification",
                    ["operations-file"] = opsFile
                }, "request-operations", catalog);
                return Completed("sess-" + evKey);
            }, catalog, config);

            var opId = Str(start, "operation_id")!;
            var receipt = new JsonObject { ["operation_id"] = opId, ["status"] = replyStatus };
            if (deliveryRef is not null) receipt["delivery_reference"] = deliveryRef;
            var resFile = Path.Combine(root, evKey + ".json");
            await File.WriteAllTextAsync(resFile, receipt.ToJsonString(), Utf8);

            Task<JsonObject> SubmitReceiptAsync() => Collab.RunBotAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["data-root"] = dataRoot,
                ["bot"] = "demo",
                ["event"] = evKey,
                ["result-file"] = resFile
            }, "result", (_, _) => throw new InvalidOperationException("Must not re-invoke LLM after reply receipt"), catalog, config);

            var submissions = await Task.WhenAll(Task.Run(SubmitReceiptAsync), Task.Run(SubmitReceiptAsync));
            var end = submissions[0];
            Expect(Str(submissions[1], "status") == expectedRespStatus, "the duplicate receipt must observe the same terminal state");
            Expect(Str(end, "status") == expectedRespStatus, $"unexpected status for {evKey}: {end.ToJsonString()}");
            Expect(Str(end, "delivery_status") == expectedDeliveryStatus, $"unexpected delivery_status for {evKey}");
            if (expectedRespStatus == "stopped")
                Expect(Str(end["stop"] as JsonObject, "stage") == "delivery", $"expected delivery stop stage for {evKey}");

            var ledgerPath = Path.Combine(dataRoot, "deliveries", "demo.jsonl");
            var ledgerText = File.Exists(ledgerPath) ? await File.ReadAllTextAsync(ledgerPath, Utf8) : "";
            Expect(ledgerText.Split('\n').Count(line => line.Contains(opId, StringComparison.Ordinal)) == (expectLedgerEntry ? 1 : 0),
                $"delivery ledger must record each accepted reply receipt only once for {evKey}");
        }
    }

    private static async Task TestRecordSyncFailureHandlingAsync(string root)
    {
        var (catalog, config, dataRoot, inputPath) = await SetupSimpleEnvAsync(root, "record-sync-fail");
        // complete 時の record-status=failed は確定済み quiet を維持したまま stopped(stage=record_sync) を返し pending-records へ追記する。
        var resp = await Collab.RunBotAsync(BotFlags(dataRoot, "demo", "ev-sync-fail", "routine", inputPath), "start", async (_, _) =>
        {
            var (eventId, token) = ReadActiveTurn(dataRoot, "demo", "ev-sync-fail");
            await Collab.RunAgentAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["data-root"] = dataRoot,
                ["event-id"] = eventId,
                ["turn-token"] = token,
                ["outcome"] = "quiet",
                ["reason"] = "No notification needed",
                ["record-status"] = "failed",
                ["record-note"] = "git push rejected"
            }, "complete", catalog);
            return Completed("sess-sync-fail");
        }, catalog, config);

        Expect(Str(resp, "status") == "stopped", "record_sync failure must stop rather than appear as quiet finished");
        Expect(Str(resp, "outcome") == "quiet", "committed outcome must be preserved");
        Expect(Str(resp["stop"] as JsonObject, "stage") == "record_sync", "expected record_sync stop stage");
        Expect(Str(resp["stop"]?["confirmation_status"] as JsonObject, "judgment") == "confirmed", "judgment must remain confirmed");
        Expect(Str(resp["stop"]?["confirmation_status"] as JsonObject, "record_sync") == "failed", "record_sync must be failed");
        var pendingPath = Path.Combine(dataRoot, "pending-records", "demo.jsonl");
        Expect(File.Exists(pendingPath) && (await File.ReadAllTextAsync(pendingPath, Utf8)).Contains("git push rejected", StringComparison.Ordinal),
            "pending-records ledger must contain failed sync record");
    }

    private static async Task TestStatusResultCorrelationAndRepeatedWritesAsync(string root)
    {
        var (catalog, config, dataRoot, inputPath) = await SetupSimpleEnvAsync(root, "status-correlation");
        const string ev = "ev-correlate";
        var start = await Collab.RunBotAsync(BotFlags(dataRoot, "demo", ev, "chat", inputPath), "start", async (_, _) =>
        {
            var (eventId, token) = ReadActiveTurn(dataRoot, "demo", ev);
            await RequestOpsAsync(catalog, dataRoot, eventId, token,
                Operation("demo-write", "body", "same arguments"),
                Operation("demo-write", "body", "same arguments"));
            return Completed("session-correlate");
        }, catalog, config);
        var opId = Str(start, "operation_id")!;
        Expect(Str(start, "status") == "execute" && !string.IsNullOrWhiteSpace(opId), "expected first write without a claim");
        var eventDir = Path.Combine(dataRoot, "events", Str(start, "event_id")!);
        Expect(!Directory.Exists(Path.Combine(eventDir, "claims")), "events must not create claim markers");

        var status = await Collab.RunBotAsync(EventFlags(dataRoot, ev), "status", MustNotRun, catalog, config);
        Expect(Str(status, "status") == "waiting" && Str(status, "operation_id") == opId && !status.ContainsKey("claims"),
            "status must identify the pending operation without claim data or another backend run");

        var changedInput = Path.Combine(root, "changed-input.txt");
        await File.WriteAllTextAsync(changedInput, "changed input", Utf8);
        var resumed = await Collab.RunBotAsync(BotFlags(dataRoot, "demo", ev, "chat", changedInput), "start", MustNotRun, catalog, config);
        Expect(Str(resumed, "status") == "waiting" && Str(resumed, "operation_id") == opId,
            "same event ID must recover the pending operation without strict input matching");
        Expect(await File.ReadAllTextAsync(Path.Combine(eventDir, "input.txt"), Utf8) == await File.ReadAllTextAsync(inputPath, Utf8),
            "recovering the event must retain the original input");

        await ExpectThrowsAsync("unexpected_result", () =>
            SubmitResultAsync(root, dataRoot, ev, "wrong-operation-id", "not this operation", MustNotRun, catalog, config));
        var second = await SubmitResultAsync(root, dataRoot, ev, opId, "first write receipt", MustNotRun, catalog, config);
        var secondId = Str(second, "operation_id")!;
        Expect(Str(second, "status") == "execute" && !string.IsNullOrWhiteSpace(secondId) && secondId != opId,
            "identical arguments must not suppress the second write or reuse its operation ID");

        var stale = await SubmitResultAsync(root, dataRoot, ev, opId, "first write receipt", MustNotRun, catalog, config);
        Expect(Str(stale, "status") == "waiting" && Str(stale, "operation_id") == secondId,
            "resubmitting the recorded receipt must recover the pending operation rather than advance it");

        var final = await SubmitResultAsync(root, dataRoot, ev, secondId, "second write receipt", async (input, _) =>
        {
            Expect(input.SessionId == "session-correlate", "same event must continue in its existing session");
            var (eventId, token) = ReadActiveTurn(dataRoot, "demo", ev);
            await CompleteQuietlyAsync(catalog, dataRoot, eventId, token);
            return Completed("session-correlate");
        }, catalog, config);
        Expect(Str(final, "status") == "finished", "correct receipt must finish the same event");
        var receipts = Directory.GetFiles(Path.Combine(eventDir, "results"), "result-*.json")
            .Select(file => JsonHelp.ParseObject(File.ReadAllText(file, Utf8)))
            .ToDictionary(receipt => Str(receipt, "operation_id")!, receipt => Str(receipt, "body"), StringComparer.Ordinal);
        Expect(receipts.Count == 2 && receipts[opId] == "first write receipt" && receipts[secondId] == "second write receipt",
            "both real results must remain attributed to their own operation IDs");

        static Task<FacadeRunOutcome> MustNotRun(FacadeRunInput _, CancellationToken __) =>
            throw new InvalidOperationException("Must not launch a backend while resolving operation correlation.");
    }

    private static async Task TestPreparedToConfirmedAndPreparingRecoveryAsync(string root)
    {
        var (catalog, config, dataRoot, inputPath) = await SetupSimpleEnvAsync(root, "prep-confirm-recover");

        // 1. prepared -> succeeded(delivery_reference付き) -> confirmed 遷移を検証。
        var start = await Collab.RunBotAsync(BotFlags(dataRoot, "demo", "ev-prep-to-conf", "routine", inputPath), "start", async (_, _) =>
        {
            var (eventId, token) = ReadActiveTurn(dataRoot, "demo", "ev-prep-to-conf");
            var opsFile = WriteOps(dataRoot, eventId, new JsonArray(new JsonObject
            {
                ["capability_id"] = "demo-reply",
                ["arguments"] = new JsonObject { ["body"] = "Confirm me later" }
            }));
            await Collab.RunAgentAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["data-root"] = dataRoot, ["event-id"] = eventId, ["turn-token"] = token,
                ["reason"] = "Send notification", ["operations-file"] = opsFile
            }, "request-operations", catalog);
            return Completed("sess-prep-conf");
        }, catalog, config);

        var opId = Str(start, "operation_id")!;
        var prepFile = Path.Combine(root, "prep-1.json");
        await File.WriteAllTextAsync(prepFile, new JsonObject { ["operation_id"] = opId, ["status"] = "prepared" }.ToJsonString(), Utf8);
        var prepResp = await Collab.RunBotAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["data-root"] = dataRoot, ["bot"] = "demo", ["event"] = "ev-prep-to-conf", ["result-file"] = prepFile
        }, "result", (_, _) => throw new InvalidOperationException("Must not re-invoke LLM"), catalog, config);
        Expect(Str(prepResp, "status") == "finished" && Str(prepResp, "delivery_status") == "prepared", "expected prepared finished");

        var confFile = Path.Combine(root, "conf-1.json");
        await File.WriteAllTextAsync(confFile, new JsonObject
        {
            ["operation_id"] = opId, ["status"] = "succeeded", ["delivery_reference"] = "msg-conf-1"
        }.ToJsonString(), Utf8);
        var confResp = await Collab.RunBotAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["data-root"] = dataRoot, ["bot"] = "demo", ["event"] = "ev-prep-to-conf", ["result-file"] = confFile
        }, "result", (_, _) => throw new InvalidOperationException("Must not re-invoke LLM"), catalog, config);
        Expect(Str(confResp, "status") == "finished" && Str(confResp, "delivery_status") == "confirmed"
            && Str(confResp, "delivery_reference") == "msg-conf-1", "expected prepared -> confirmed transition");

        // 2. preparing 中断状態から bot start の再実行で復旧できることを検証。
        var recKey = "ev-preparing-recover";
        var recEventId = Collab.ComputeEventId("demo", recKey);
        var recEventDir = Path.Combine(dataRoot, "events", recEventId);
        Directory.CreateDirectory(recEventDir);
        var recText = await File.ReadAllTextAsync(inputPath, Utf8);
        await File.WriteAllTextAsync(Path.Combine(recEventDir, "input.txt"), recText, Utf8);
        await File.WriteAllTextAsync(Path.Combine(recEventDir, "state.json"), new JsonObject
        {
            ["event_id"] = recEventId,
            ["bot_id"] = "demo",
            ["event_key"] = recKey,
            ["trigger"] = "routine",
            ["step"] = 0,
            ["turn"] = 0,
            ["effects"] = new JsonArray(),
            ["pending_operations"] = new JsonArray(),
            ["recorded_results"] = new JsonObject(),
            ["record_sync_status"] = "not_applicable",
            ["configured_execution"] = config.ResolveForBot("demo").ToJson(),
            ["selected_role"] = "primary",
            ["selected_target"] = config.DefaultPrimary.ToJson(),
            ["attempts"] = new JsonArray(),
            ["fallback"] = new JsonObject { ["switched"] = false, ["reason"] = null },
            ["phase"] = "preparing"
        }.ToJsonString(), Utf8);

        var recovered = await Collab.RunBotAsync(BotFlags(dataRoot, "demo", recKey, "routine", inputPath), "start", async (_, _) =>
        {
            var (eventId, token) = ReadActiveTurn(dataRoot, "demo", recKey);
            await Collab.RunAgentAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["data-root"] = dataRoot, ["event-id"] = eventId, ["turn-token"] = token,
                ["outcome"] = "quiet", ["reason"] = "Recovered from preparing"
            }, "complete", catalog);
            return Completed("sess-recovered");
        }, catalog, config);
        Expect(Str(recovered, "status") == "finished" && Str(recovered, "outcome") == "quiet",
            "expected recovery from interrupted preparing phase");
    }

    private static async Task TestHelpInterfacesAsync()
    {
        var botHelp = await Collab.RunBotAsync(new Dictionary<string, string>(StringComparer.Ordinal), "--help");
        var agentHelp = await Collab.RunAgentAsync(new Dictionary<string, string>(StringComparer.Ordinal), "--help");
        Expect(Str(botHelp, "interface") == "bot" && !Str(botHelp, "usage")!.Contains("record-effect"), "bot help must stay separate from agent");
        Expect(botHelp["commands"]!.AsArray().All(command => command?.GetValue<string>() != "claim")
            && !Str(botHelp, "usage")!.Contains("bot claim", StringComparison.Ordinal), "bot help must not advertise any claim command");
        Expect(Str(agentHelp, "interface") == "agent" && !Str(agentHelp, "usage")!.Contains("bot claim"), "agent help must stay separate from bot");
    }

    private static async Task<(BotCatalog Catalog, ExecutionConfig Config, string DataRoot, string InputPath)> SetupSimpleEnvAsync(string root, string name)
    {
        var dir = Path.Combine(root, name);
        var dataRoot = Path.Combine(dir, "data");
        Directory.CreateDirectory(dataRoot);
        var catPath = Path.Combine(dir, "catalog.json");
        await File.WriteAllTextAsync(catPath, """
            {
              "capabilities": [
                { "capability_id": "demo-fetch", "effect": "read", "description": "Read", "required_arguments": ["target"] },
                { "capability_id": "demo-write", "effect": "write", "description": "Write", "required_arguments": ["body"] },
                { "capability_id": "demo-reply", "effect": "reply", "description": "Reply", "required_arguments": ["body"] }
              ],
              "resources": [
                { "resource_id": "mem", "path": "bots/demo/state.md", "writers": ["demo"] }
              ],
              "bots": [
                { "bot_id": "demo", "outreach": true, "resources": ["mem"], "capabilities": ["demo-fetch", "demo-write", "demo-reply"] }
              ]
            }
            """, Utf8);
        var inputPath = Path.Combine(dir, "input.txt");
        await File.WriteAllTextAsync(inputPath, "test input for " + name, Utf8);
        var catalog = BotCatalog.Load(catPath);
        var config = new ExecutionConfig(
            FacadeCli: "stub-facade",
            TimeoutSeconds: 60,
            RepositoryPath: null,
            Branch: "main",
            DefaultPrimary: new AgentTargetSpec("codex", "model-a", "low"),
            DefaultSecondary: new AgentTargetSpec("github-copilot", "model-b", "medium"),
            Bots: new Dictionary<string, BotExecutionOverride>(StringComparer.Ordinal));
        return (catalog, config, dataRoot, inputPath);
    }

    private static Dictionary<string, string> BotFlags(string dataRoot, string bot, string ev, string trigger, string inputPath) =>
        new(StringComparer.Ordinal)
        {
            ["data-root"] = dataRoot,
            ["bot"] = bot,
            ["event"] = ev,
            ["trigger"] = trigger,
            ["text-file"] = inputPath
        };

    private static Dictionary<string, string> EventFlags(string dataRoot, string ev) =>
        new(StringComparer.Ordinal) { ["data-root"] = dataRoot, ["bot"] = "demo", ["event"] = ev };

    private static JsonObject Operation(string capability, string argument, string value) =>
        new() { ["capability_id"] = capability, ["arguments"] = new JsonObject { [argument] = value } };

    private static async Task<string> RequestOpsAsync(BotCatalog catalog, string dataRoot, string eventId, string token, params JsonObject[] ops)
    {
        var path = WriteOps(dataRoot, eventId, new JsonArray(ops),
            "ops-" + token + ".json");
        await Collab.RunAgentAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["data-root"] = dataRoot, ["event-id"] = eventId, ["turn-token"] = token,
            ["reason"] = "Need operation results", ["operations-file"] = path
        }, "request-operations", catalog);
        return path;
    }

    private static Task<JsonObject> CompleteQuietlyAsync(BotCatalog catalog, string dataRoot, string eventId, string token) =>
        Collab.RunAgentAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["data-root"] = dataRoot, ["event-id"] = eventId, ["turn-token"] = token,
            ["outcome"] = "quiet", ["reason"] = "Done"
        }, "complete", catalog);

    private static async Task<JsonObject> SubmitResultAsync(string root, string dataRoot, string ev, string opId, string body,
        Func<FacadeRunInput, CancellationToken, Task<FacadeRunOutcome>> runner, BotCatalog catalog, ExecutionConfig config)
    {
        var path = Path.Combine(root, ev + "-receipt.json");
        await File.WriteAllTextAsync(path, new JsonObject
        {
            ["operation_id"] = opId, ["status"] = "succeeded", ["body"] = body
        }.ToJsonString(), Utf8);
        var flags = EventFlags(dataRoot, ev);
        flags["result-file"] = path;
        return await Collab.RunBotAsync(flags, "result", runner, catalog, config);
    }

    private static (string EventId, string TurnToken) ReadActiveTurn(string dataRoot, string bot, string ev)
    {
        var eventId = Collab.ComputeEventId(bot, ev);
        var state = JsonHelp.ParseObject(File.ReadAllText(Path.Combine(dataRoot, "events", eventId, "state.json"), Utf8));
        return (eventId, JsonHelp.RequiredString(state, "turn_token"));
    }

    private static string WriteOps(string dataRoot, string eventId, JsonArray ops, string fileName = "ops.json")
    {
        var path = Path.Combine(dataRoot, "events", eventId, "scratch", fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, ops.ToJsonString(), Utf8);
        return path;
    }

    private static FacadeRunOutcome Completed(string sessionId) =>
        new("completed", 0, sessionId, "ok", "run-ok", null, null, null, null, null, "{}", "");

    private static FacadeRunOutcome Failed(string? kind, string summary, string? sessionId = null) =>
        new("failed", 1, sessionId, null, "run-fail", null, null,
            kind is null ? null : new FacadeFailure(kind, summary),
            null, summary, "{}", "");

    private static string? Str(JsonObject? obj, string key) => obj?[key]?.GetValue<string>();

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("CollabSelfTest failed: " + message);
    }

    private static async Task ExpectThrowsAsync(string expectedCode, Func<Task> action)
    {
        try { await action(); }
        catch (RuntimeFailure ex) when (ex.Code == expectedCode) { return; }
        throw new InvalidOperationException($"Expected RuntimeFailure '{expectedCode}'.");
    }

    private static void DeleteRobust(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(path, recursive: true);
    }
}
