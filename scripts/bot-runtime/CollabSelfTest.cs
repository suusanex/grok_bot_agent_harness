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
            await TestPreWorkUsageLimitFallbackAndStickinessAsync(tempRoot);
            await TestUnsafeFallbackBlockedCasesAsync(tempRoot);
            await TestTurnCommittedWinsOverFailureAsync(tempRoot);
            await TestDeliveryOutcomeSeparationAndLedgerAsync(tempRoot);
            await TestRecordSyncFailureHandlingAsync(tempRoot);
            await TestClaimsStatusAndResultIdempotencyAsync(tempRoot);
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

    private static async Task TestPreWorkUsageLimitFallbackAndStickinessAsync(string root)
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
                return Failed("usage_limit", "not_started", "You have hit your usage limit.");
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

    private static async Task TestUnsafeFallbackBlockedCasesAsync(string root)
    {
        var (catalog, config, dataRoot, inputPath) = await SetupSimpleEnvAsync(root, "fallback-block");

        // 1) workState=null (e.g. stdout empty, stderr-only usage limit) -> no fallback
        var nullResp = await Collab.RunBotAsync(BotFlags(dataRoot, "demo", "ev-null-ws", "routine", inputPath), "start",
            (_, _) => Task.FromResult(Failed("usage_limit", null, "Usage limit in stderr only")), catalog, config);
        Expect(Str(nullResp, "status") == "stopped" && nullResp["stop"]?["is_usage_limit"]?.GetValue<bool>() == true,
            "indeterminate workState must stop with is_usage_limit=true");
        Expect(Str(nullResp["stop"] as JsonObject, "fallback_decision") == "work_state_not_confirmed_unstarted", "unexpected fallback decision for null workState");

        // 2) workState=started -> no fallback
        var startedResp = await Collab.RunBotAsync(BotFlags(dataRoot, "demo", "ev-started-ws", "routine", inputPath), "start",
            (_, _) => Task.FromResult(Failed("usage_limit", "started", "Usage limit mid-work")), catalog, config);
        Expect(Str(startedResp, "status") == "stopped" && Str(startedResp["stop"] as JsonObject, "fallback_decision") == "work_state_not_confirmed_unstarted",
            "started workState must not switch");

        // 3) record-effect already recorded even if workState=not_started -> no fallback
        var effResp = await Collab.RunBotAsync(BotFlags(dataRoot, "demo", "ev-effect-ws", "routine", inputPath), "start", async (_, _) =>
        {
            var (eventId, token) = ReadActiveTurn(dataRoot, "demo", "ev-effect-ws");
            await Collab.RunAgentAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["data-root"] = dataRoot,
                ["event-id"] = eventId,
                ["turn-token"] = token,
                ["kind"] = "external-write",
                ["status"] = "succeeded",
                ["evidence"] = "saved-item-1",
                ["arguments-json"] = "{\"id\":\"1\"}"
            }, "record-effect", catalog);
            return Failed("usage_limit", "not_started", "Limit after external write");
        }, catalog, config);
        Expect(Str(effResp, "status") == "stopped" && Str(effResp["stop"] as JsonObject, "fallback_decision") == "external_effects_recorded",
            "recorded effect must block fallback");

        // 4) workspace modified -> no fallback
        var wsResp = await Collab.RunBotAsync(BotFlags(dataRoot, "demo", "ev-dirty-ws", "routine", inputPath), "start", async (input, _) =>
        {
            await File.WriteAllTextAsync(Path.Combine(input.WorkingDirectory, "touched.txt"), "dirty", Utf8);
            return Failed("usage_limit", "not_started", "Limit after workspace edit");
        }, catalog, config);
        Expect(Str(wsResp, "status") == "stopped" && Str(wsResp["stop"] as JsonObject, "fallback_decision") == "workspace_modified",
            "modified workspace must block fallback");

        // 5) generic non_zero_exit (429 etc.) -> not usage_limit, no fallback
        var rateResp = await Collab.RunBotAsync(BotFlags(dataRoot, "demo", "ev-429", "routine", inputPath), "start",
            (_, _) => Task.FromResult(Failed("non_zero_exit", "not_started", "HTTP 429 Too Many Requests")), catalog, config);
        Expect(Str(rateResp, "status") == "stopped" && rateResp["stop"]?["is_usage_limit"]?.GetValue<bool>() == false,
            "generic 429 must not be treated as usage_limit");
    }

    private static async Task TestTurnCommittedWinsOverFailureAsync(string root)
    {
        var (catalog, config, dataRoot, inputPath) = await SetupSimpleEnvAsync(root, "committed-wins");
        var resp = await Collab.RunBotAsync(BotFlags(dataRoot, "demo", "ev-commit-win", "routine", inputPath), "start", async (_, _) =>
        {
            var (eventId, token) = ReadActiveTurn(dataRoot, "demo", "ev-commit-win");
            await Collab.RunAgentAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["data-root"] = dataRoot,
                ["event-id"] = eventId,
                ["turn-token"] = token,
                ["outcome"] = "quiet",
                ["reason"] = "Already decided before exit failure"
            }, "complete", catalog);
            return Failed("usage_limit", "started", "Exited with limit after committing");
        }, catalog, config);
        Expect(Str(resp, "status") == "finished" && Str(resp, "outcome") == "quiet",
            "committed decision must win over CLI failure");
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

            var end = await Collab.RunBotAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["data-root"] = dataRoot,
                ["bot"] = "demo",
                ["event"] = evKey,
                ["result-file"] = resFile
            }, "result", (_, _) => throw new InvalidOperationException("Must not re-invoke LLM after reply receipt"), catalog, config);

            Expect(Str(end, "status") == expectedRespStatus, $"unexpected status for {evKey}: {end.ToJsonString()}");
            Expect(Str(end, "delivery_status") == expectedDeliveryStatus, $"unexpected delivery_status for {evKey}");
            if (expectedRespStatus == "stopped")
                Expect(Str(end["stop"] as JsonObject, "stage") == "delivery", $"expected delivery stop stage for {evKey}");

            var ledgerPath = Path.Combine(dataRoot, "deliveries", "demo.jsonl");
            var ledgerText = File.Exists(ledgerPath) ? await File.ReadAllTextAsync(ledgerPath, Utf8) : "";
            Expect(ledgerText.Contains(opId, StringComparison.Ordinal) == expectLedgerEntry,
                $"delivery ledger mismatch for {evKey}");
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

    private static async Task TestClaimsStatusAndResultIdempotencyAsync(string root)
    {
        var (catalog, config, dataRoot, inputPath) = await SetupSimpleEnvAsync(root, "claims-idemp");
        var start = await Collab.RunBotAsync(BotFlags(dataRoot, "demo", "ev-claim-1", "chat", inputPath), "start", async (_, _) =>
        {
            var (eventId, token) = ReadActiveTurn(dataRoot, "demo", "ev-claim-1");
            var opsFile = WriteOps(dataRoot, eventId, new JsonArray(new JsonObject
            {
                ["capability_id"] = "demo-fetch",
                ["arguments"] = new JsonObject { ["target"] = "t1" }
            }));
            await Collab.RunAgentAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["data-root"] = dataRoot,
                ["event-id"] = eventId,
                ["turn-token"] = token,
                ["reason"] = "fetch once",
                ["operations-file"] = opsFile
            }, "request-operations", catalog);
            return Completed("sess-claim-1");
        }, catalog, config);

        var opId = Str(start, "operation_id")!;
        var c1 = await Collab.RunBotAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["data-root"] = dataRoot, ["bot"] = "demo", ["event"] = "ev-claim-1", ["target"] = "operation", ["operation-id"] = opId
        }, "claim", null, catalog, config);
        var c2 = await Collab.RunBotAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["data-root"] = dataRoot, ["bot"] = "demo", ["event"] = "ev-claim-1", ["target"] = "operation", ["operation-id"] = opId
        }, "claim", null, catalog, config);
        Expect(c1["claimed"]?.GetValue<bool>() == true && c2["claimed"]?.GetValue<bool>() == false, "operation claim must succeed once");

        // bot start on waiting with claimed operation returns waiting without re-dispatching
        var resumed = await Collab.RunBotAsync(BotFlags(dataRoot, "demo", "ev-claim-1", "chat", inputPath), "start",
            (_, _) => throw new InvalidOperationException("Must not launch LLM on waiting resume"), catalog, config);
        Expect(Str(resumed, "status") == "waiting", "waiting resume with claim must return waiting");

        var r1 = await Collab.RunBotAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["data-root"] = dataRoot, ["bot"] = "demo", ["event"] = "ev-claim-1", ["target"] = "report"
        }, "claim", null, catalog, config);
        var r2 = await Collab.RunBotAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["data-root"] = dataRoot, ["bot"] = "demo", ["event"] = "ev-claim-1", ["target"] = "report"
        }, "claim", null, catalog, config);
        Expect(r1["claimed"]?.GetValue<bool>() == true && r2["claimed"]?.GetValue<bool>() == false, "report claim must succeed once");

        var statusResp = await Collab.RunBotAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["data-root"] = dataRoot, ["bot"] = "demo", ["event"] = "ev-claim-1"
        }, "status", null, catalog, config);
        Expect(Str(statusResp, "status") == "waiting" && statusResp["claims"]?["report_claimed"]?.GetValue<bool>() == true,
            "bot status must read saved state and claim marker without restarting");

        var resFile = Path.Combine(root, "idemp-res.json");
        await File.WriteAllTextAsync(resFile, new JsonObject { ["operation_id"] = opId, ["status"] = "succeeded", ["body"] = "ok" }.ToJsonString(), Utf8);
        var firstRes = await Collab.RunBotAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["data-root"] = dataRoot, ["bot"] = "demo", ["event"] = "ev-claim-1", ["result-file"] = resFile
        }, "result", async (_, _) =>
        {
            var (eventId, token) = ReadActiveTurn(dataRoot, "demo", "ev-claim-1");
            await Collab.RunAgentAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["data-root"] = dataRoot, ["event-id"] = eventId, ["turn-token"] = token, ["outcome"] = "quiet", ["reason"] = "done"
            }, "complete", catalog);
            return Completed("sess-claim-1");
        }, catalog, config);
        Expect(Str(firstRes, "status") == "finished", "first result did not finish");

        // Same result resubmitted -> idempotent finished without re-invoking LLM
        var dupRes = await Collab.RunBotAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["data-root"] = dataRoot, ["bot"] = "demo", ["event"] = "ev-claim-1", ["result-file"] = resFile
        }, "result", (_, _) => throw new InvalidOperationException("Must not re-run on duplicate result"), catalog, config);
        Expect(Str(dupRes, "status") == "finished", "duplicate identical result must be idempotent");

        // Different result resubmitted -> result_conflict
        var badResFile = Path.Combine(root, "idemp-res-bad.json");
        await File.WriteAllTextAsync(badResFile, new JsonObject { ["operation_id"] = opId, ["status"] = "failed", ["body"] = "tampered" }.ToJsonString(), Utf8);
        await ExpectThrowsAsync("result_conflict", () => Collab.RunBotAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["data-root"] = dataRoot, ["bot"] = "demo", ["event"] = "ev-claim-1", ["result-file"] = badResFile
        }, "result", null, catalog, config));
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

        var altConfFile = Path.Combine(root, "conf-2.json");
        await File.WriteAllTextAsync(altConfFile, new JsonObject
        {
            ["operation_id"] = opId, ["status"] = "succeeded", ["delivery_reference"] = "msg-conf-2"
        }.ToJsonString(), Utf8);
        await ExpectThrowsAsync("result_conflict", () => Collab.RunBotAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["data-root"] = dataRoot, ["bot"] = "demo", ["event"] = "ev-prep-to-conf", ["result-file"] = altConfFile
        }, "result", null, catalog, config));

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
                { "capability_id": "demo-reply", "effect": "reply", "description": "Reply", "required_arguments": ["body"] }
              ],
              "resources": [
                { "resource_id": "mem", "path": "bots/demo/state.md", "writers": ["demo"] }
              ],
              "bots": [
                { "bot_id": "demo", "outreach": true, "resources": ["mem"], "capabilities": ["demo-fetch", "demo-reply"] }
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

    private static (string EventId, string TurnToken) ReadActiveTurn(string dataRoot, string bot, string ev)
    {
        var eventId = Collab.ComputeEventId(bot, ev);
        var state = JsonHelp.ParseObject(File.ReadAllText(Path.Combine(dataRoot, "events", eventId, "state.json"), Utf8));
        return (eventId, JsonHelp.RequiredString(state, "turn_token"));
    }

    private static string WriteOps(string dataRoot, string eventId, JsonArray ops)
    {
        var path = Path.Combine(dataRoot, "events", eventId, "scratch", "ops.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, ops.ToJsonString(), Utf8);
        return path;
    }

    private static FacadeRunOutcome Completed(string sessionId) =>
        new("completed", 0, sessionId, "ok", "run-ok", null, null, null, null, null, "{}", "");

    private static FacadeRunOutcome Failed(string kind, string? workState, string summary) =>
        new("failed", 1, null, null, "run-fail", null, null,
            new FacadeFailure(kind, summary, 1, "run-fail", null, null, workState),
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
