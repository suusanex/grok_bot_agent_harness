#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property Nullable=enable
#:property ImplicitUsings=enable
#:include bot-runtime/JsonHelp.cs
#:include bot-runtime/Definitions.cs
#:include bot-runtime/GitProcess.cs
#:include bot-runtime/State.cs
#:include bot-runtime/MemoryDiff.cs
#:include bot-runtime/Publisher.cs
#:include bot-runtime/Host.cs
#:include bot-runtime/AgentAdapter.cs
#:include bot-runtime/Outreach.cs
#:include bot-runtime/DotExchange.cs
#:include bot-runtime/FacadeClient.cs
#:include bot-runtime/Collab.cs
#:include bot-runtime/CollabSelfTest.cs
#:include bot-runtime/SelfTest.cs

// 共通Runtime。判断そのものは行わず、保全・検査・公開・次の一手だけを返す。

using BotRuntime;

return await BotRuntimeEntry.RunAsync(args);

static class BotRuntimeEntry
{
    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            if (args is ["--dot-exchange-self-test"])
            {
                await DotExchange.SelfTestAsync();
                Console.WriteLine("DOT_EXCHANGE_SELF_TEST_OK");
                return 0;
            }
            if (args is ["--collab-self-test"])
            {
                await CollabSelfTest.RunAsync();
                Console.WriteLine("COLLAB_SELF_TEST_OK");
                return 0;
            }
            if (args is ["--outreach-self-test"])
            {
                await RuntimeSelfTest.OutreachAsync();
                Console.WriteLine("OUTREACH_SELF_TEST_OK");
                return 0;
            }
            if (args.Length == 1 && args[0] == "--self-test")
            {
                try
                {
                    await RuntimeSelfTest.RunAsync();
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("BOT_RUNTIME_SELF_TEST_FAILED");
                    Console.Error.WriteLine(ex);
                    return 1;
                }
                Console.WriteLine("BOT_RUNTIME_SELF_TEST_OK");
                return 0;
            }

            if (args.Length == 0) throw new RuntimeFailure("usage", Usage());
            var command = args[0];
            if (command is "bot" or "agent")
            {
                if (args.Length < 2)
                    throw new RuntimeFailure("usage", $"Missing subcommand for '{command}'." + Environment.NewLine + Usage());
                var subcommand = args[1];
                var subFlags = ParseFlags(args.Skip(2).ToArray());
                var collabResult = command == "bot"
                    ? await Collab.RunBotAsync(subFlags, subcommand)
                    : await Collab.RunAgentAsync(subFlags, subcommand);
                Console.WriteLine(JsonHelp.Write(collabResult));
                return 0;
            }
            var flags = ParseFlags(args.Skip(1).ToArray());
            if (command is "start" or "result" or "publish")
            {
                var result = await Outreach.RunAsync(command, flags);
                Console.WriteLine(JsonHelp.Write(result));
                return 0;
            }
            if (command == "record-effect")
            {
                var result = await Outreach.RecordEffectAsync(flags);
                Console.WriteLine(JsonHelp.Write(result));
                return 0;
            }
            if (command == "request-operations")
            {
                var result = await Outreach.RequestOperationsAsync(flags);
                Console.WriteLine(JsonHelp.Write(result));
                return 0;
            }
            if (command == "complete")
            {
                var result = await Outreach.CompleteAsync(flags);
                Console.WriteLine(JsonHelp.Write(result));
                return 0;
            }
            if (command == "dot-exchange")
            {
                var result = await DotExchange.RunAsync(flags);
                Console.WriteLine(JsonHelp.Write(result));
                return 0;
            }
            var catalog = BotCatalog.Resolve(flags);
            var host = new RuntimeHost(catalog, Required(flags, "data-root"), Required(flags, "remote"), flags.GetValueOrDefault("branch", "main"));
            if (command == "judge")
            {
                var intake = flags.GetValueOrDefault("intake");
                var judged = await AgentAdapter.JudgeAsync(
                    host,
                    Required(flags, "data-root"),
                    string.IsNullOrWhiteSpace(intake) ? null : intake,
                    string.IsNullOrWhiteSpace(intake) ? AcceptFrom(flags, "message") : null,
                    Required(flags, "policy-file"),
                    AgentAdapter.LaunchGrokAsync);
                Console.WriteLine(JsonHelp.Write(judged));
                return 0;
            }
            var action = command switch
            {
                "accept" => await host.AcceptAsync(AcceptFrom(flags, "message")),
                "read-view" => await host.AcceptAsync(AcceptFrom(flags, "registered_view")),
                "submit-decision" => await host.SubmitDecisionAsync(Required(flags, "intake"), await File.ReadAllTextAsync(Required(flags, "decision-file"))),
                "return-result" => await host.ReturnResultAsync(Required(flags, "intake"), Required(flags, "operation"), await File.ReadAllTextAsync(Required(flags, "result-file"))),
                "resume" => await host.ResumeAsync(Required(flags, "intake")),
                "recover-publication" => await host.RecoverPublicationAsync(Required(flags, "transaction")),
                "record-delivery" => await host.RecordDeliveryAsync(Required(flags, "operation"), await File.ReadAllTextAsync(Required(flags, "evidence-file"))),
                _ => throw new RuntimeFailure("usage", Usage())
            };
            Console.WriteLine(JsonHelp.Write(action));
            return 0;
        }
        catch (RuntimeFailure ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static AcceptRequest AcceptFrom(Dictionary<string, string> flags, string defaultKind)
    {
        var kind = flags.GetValueOrDefault("input-kind", defaultKind);
        var scope = kind == "registered_view" ? Required(flags, "view") : Required(flags, "scope");
        var text = flags.TryGetValue("text-file", out var path) ? File.ReadAllText(path) : "";
        return new AcceptRequest(
            Required(flags, "bot"),
            Required(flags, "namespace"),
            Required(flags, "environment"),
            scope,
            kind,
            flags.GetValueOrDefault("source-ref"),
            text,
            flags.GetValueOrDefault("trigger", "manual"),
            flags.GetValueOrDefault("capability"));
    }

    private static Dictionary<string, string> ParseFlags(string[] args)
    {
        var flags = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (!token.StartsWith("--", StringComparison.Ordinal)) throw new RuntimeFailure("usage", Usage());
            var key = token[2..];
            string value;
            var eq = key.IndexOf('=');
            if (eq >= 0)
            {
                value = key[(eq + 1)..];
                key = key[..eq];
            }
            else
            {
                if (i + 1 >= args.Length) throw new RuntimeFailure("usage", Usage());
                value = args[++i];
            }
            flags[key] = value;
        }
        return flags;
    }

    private static string Required(Dictionary<string, string> flags, string name) =>
        flags.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : throw new RuntimeFailure("usage", "Missing --" + name + Environment.NewLine + Usage());

    private static string Usage() =>
        """
        Catalog option (all runtime commands): [--catalog <file>] (defaults to ./bots/catalog.json)
        Direct Collab (Bot):   bot start | status | claim | result --data-root <dir> --bot <id> --event <key> [...]
        Direct Collab (Agent): agent record-effect | request-operations | complete --data-root <dir> --event-id <id> --turn-token <tok> [...]
        Outreach: start | result | publish --bot --event --data-root --remote [--branch main --catalog <file> --openclaw-agent <id>]
        start: --trigger --text-file; result: --result-file
        Turn tools: record-effect | request-operations | complete --data-root --event-id --turn-token
        DotExchange: dot-exchange --data-root --remote [--branch main --catalog <file> --exchange-dir <dir> --bots <bot1,bot2> --mode once|watch --openclaw-agent <id> --fallback-seconds 300 --max-seconds <n>]
        Self-tests: --self-test | --outreach-self-test | --dot-exchange-self-test | --collab-self-test
        Commands: accept, read-view, submit-decision, return-result, resume, recover-publication, record-delivery, judge, --self-test
        Common: --data-root --remote [--branch main --catalog <file>] --namespace --environment
        judge: --policy-file (--intake | --bot --scope --text-file [--source-ref])
        accept: --bot --scope --text-file [--source-ref --trigger --input-kind --capability]
        read-view: --bot --view [--source-ref]
        submit-decision: --intake --decision-file
        return-result: --intake --operation --result-file
        resume: --intake
        recover-publication: --transaction
        record-delivery: --operation --evidence-file
        """;
}
