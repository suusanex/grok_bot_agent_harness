#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property Nullable=enable
#:property ImplicitUsings=enable
#:include ../scripts/bot-runtime/JsonHelp.cs
#:include ../scripts/bot-runtime/Definitions.cs
#:include ../scripts/bot-runtime/GitProcess.cs
#:include ../scripts/bot-runtime/State.cs
#:include ../scripts/bot-runtime/MemoryDiff.cs
#:include ../scripts/bot-runtime/Publisher.cs
#:include ../scripts/bot-runtime/Host.cs
#:include ../scripts/bot-runtime/AgentAdapter.cs
#:include ../scripts/bot-runtime/Outreach.cs
#:include ../scripts/bot-runtime/DotExchange.cs

using System.Text;
using System.Text.Json.Nodes;
using BotRuntime;

// 公開ハーネス単体で「x-fetch (search) 要求 → 結果返却 → Round 2 判断 → native-reply / 記憶Git公開」を通すデモ。

var utf8 = new UTF8Encoding(false);
var repoRoot = FindSampleRoot();
var demoRoot = Path.Combine(repoRoot, "samples", "x-search-demo");
var seedSource = Path.Combine(demoRoot, "repo-seed");
var inputFile = Path.Combine(demoRoot, "inputs", "routine-trigger.txt");
var stubResultTemplate = Path.Combine(demoRoot, "results", "x-fetch-sample-result.json");

var tempRoot = Path.Combine(Path.GetTempPath(), "harness-x-search-demo-" + Guid.NewGuid().ToString("N")[..8]);
var remote = Path.Combine(tempRoot, "remote.git");
var seedWork = Path.Combine(tempRoot, "seed");
var dataRoot = Path.Combine(tempRoot, "data");

try
{
    Directory.CreateDirectory(tempRoot);
    await GitProcess.RequiredAsync(tempRoot, "init", "--bare", "-b", "main", remote);
    CopyDirectory(seedSource, seedWork);
    await GitProcess.RequiredAsync(seedWork, "init", "-b", "main");
    await GitProcess.RequiredAsync(seedWork, "add", "-A");
    await GitProcess.RequiredAsync(seedWork, "commit", "-m", "sample seed");
    await GitProcess.RequiredAsync(seedWork, "remote", "add", "origin", remote);
    await GitProcess.RequiredAsync(seedWork, "push", "-u", "origin", "main");

    var catalogPath = Path.Combine(seedSource, "bots", "catalog.json");
    var catalog = BotCatalog.Load(catalogPath);
    const string eventKey = "routine:sample-x-advisor:2026-12-07T09:00:00+09:00";
    var eventId = Outreach.ComputeEventId(remote, "main", "sample-x-advisor", eventKey);
    var flags = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["catalog"] = catalogPath,
        ["data-root"] = dataRoot,
        ["remote"] = remote,
        ["branch"] = "main",
        ["bot"] = "sample-x-advisor",
        ["event"] = eventKey,
        ["trigger"] = "routine",
        ["text-file"] = inputFile
    };

    // 1. Round 1: Outreach start -> x-fetch (kind="search") を request-operations で確定
    var startResult = await Outreach.RunAsync("start", flags, async roundDir =>
    {
        var prompt = File.ReadAllText(Path.Combine(roundDir, "prompt.md"), utf8);
        Require(prompt.Contains("x-fetch", StringComparison.Ordinal), "Prompt must describe x-fetch capability.");
        var eventDir = Path.GetDirectoryName(Path.GetDirectoryName(roundDir)!)!;
        var state = JsonHelp.ParseObject(File.ReadAllText(Path.Combine(eventDir, "state.json"), utf8));
        var opsFile = Path.Combine(eventDir, "scratch", "ops-1.json");
        Directory.CreateDirectory(Path.GetDirectoryName(opsFile)!);
        var ops = new JsonArray(new JsonObject
        {
            ["capability_id"] = "x-fetch",
            ["arguments"] = new JsonObject
            {
                ["kind"] = "search",
                ["query"] = ".NET File-based apps min_faves:10 lang:ja"
            }
        });
        File.WriteAllText(opsFile, ops.ToJsonString(), utf8);
        await Outreach.RequestOperationsAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["catalog"] = catalogPath,
            ["data-root"] = dataRoot,
            ["event-id"] = eventId,
            ["turn-token"] = JsonHelp.RequiredString(state, "turn_token"),
            ["reason"] = "最新の投稿実例を補うため起動元の X 検索を依頼する",
            ["operations-file"] = opsFile
        }, catalog);
        return new AgentRun(0, "", "", false);
    }, catalog);

    Require(startResult["status"]?.GetValue<string>() == "execute", "Expected execute status for x-fetch.");
    var fetchOpId = startResult["operation_id"]!.GetValue<string>();
    var fetchCap = startResult["operation"]?["capability_id"]?.GetValue<string>();
    var fetchKind = startResult["operation"]?["arguments"]?["kind"]?.GetValue<string>();
    Require(fetchCap == "x-fetch" && fetchKind == "search", "Expected x-fetch search operation.");

    // 2. X検索結果（架空スタブ）を返却し、Round 2 の再判断で native-reply + 記憶更新を生成
    var resultJson = JsonHelp.ParseObject(await File.ReadAllTextAsync(stubResultTemplate, utf8));
    resultJson["operation_id"] = fetchOpId;
    var fetchResultFile = Path.Combine(tempRoot, "x-fetch-result.json");
    await File.WriteAllTextAsync(fetchResultFile, JsonHelp.Write(resultJson), utf8);

    var round2Flags = new Dictionary<string, string>(flags, StringComparer.Ordinal)
    {
        ["result-file"] = fetchResultFile
    };
    var round2Result = await Outreach.RunAsync("result", round2Flags, async roundDir =>
    {
        var workspace = Path.Combine(Path.GetDirectoryName(roundDir)!, "workspace");
        var savedResultPath = Path.Combine(workspace, "bots", "sample-x-advisor", "events", eventId, "result-1.json");
        Require(File.Exists(savedResultPath), "Expected result-1.json inside Round 2 workspace.");
        var savedResult = File.ReadAllText(savedResultPath, utf8);
        Require(savedResult.Contains("@example_dev", StringComparison.Ordinal), "Expected stub post author inside result-1.json.");

        var statePath = Path.Combine(workspace, "bots", "sample-x-advisor", "state.md");
        var updatedStateText = File.ReadAllText(statePath, utf8).Replace(
            "- last_reviewed_topic: (none)",
            "- last_reviewed_topic: .NET File-based apps (@example_dev)",
            StringComparison.Ordinal);
        File.WriteAllText(statePath, updatedStateText, utf8);

        var eventDir = Path.GetDirectoryName(Path.GetDirectoryName(roundDir)!)!;
        var state = JsonHelp.ParseObject(File.ReadAllText(Path.Combine(eventDir, "state.json"), utf8));
        var opsFile = Path.Combine(eventDir, "scratch", "ops-2.json");
        Directory.CreateDirectory(Path.GetDirectoryName(opsFile)!);
        var ops = new JsonArray(new JsonObject
        {
            ["capability_id"] = "native-reply",
            ["arguments"] = new JsonObject
            {
                ["body"] = ".NET File-based apps の話題として @example_dev さんの投稿があります: https://x.com/example_dev/status/1900000000000000001"
            }
        });
        File.WriteAllText(opsFile, ops.ToJsonString(), utf8);
        await Outreach.RequestOperationsAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["catalog"] = catalogPath,
            ["data-root"] = dataRoot,
            ["event-id"] = eventId,
            ["turn-token"] = JsonHelp.RequiredString(state, "turn_token"),
            ["reason"] = "X検索結果に該当投稿が見つかったため通知し、確認済みトピックを状態へ記録する",
            ["operations-file"] = opsFile
        }, catalog);
        return new AgentRun(0, "", "", false);
    }, catalog);

    Require(round2Result["status"]?.GetValue<string>() == "execute", "Expected execute status for native-reply.");
    var replyOpId = round2Result["operation_id"]!.GetValue<string>();
    Require(round2Result["operation"]?["capability_id"]?.GetValue<string>() == "native-reply", "Expected native-reply operation.");

    // 3. 返信結果（delivery_reference 付き succeeded）を返却して完了
    var replyReceiptFile = Path.Combine(tempRoot, "reply-receipt.json");
    await File.WriteAllTextAsync(replyReceiptFile, new JsonObject
    {
        ["operation_id"] = replyOpId,
        ["status"] = "succeeded",
        ["delivery_reference"] = "sample-demo-msg-001"
    }.ToJsonString(), utf8);

    var finalFlags = new Dictionary<string, string>(flags, StringComparer.Ordinal)
    {
        ["result-file"] = replyReceiptFile
    };
    var finalResult = await Outreach.RunAsync("result", finalFlags, catalog: catalog);
    Require(finalResult["status"]?.GetValue<string>() == "finished" && finalResult["outcome"]?.GetValue<string>() == "notify",
        "Expected finished/notify after native-reply receipt.");

    // 4. Git リモート上の公開成果物を検証
    var prefix = $"bots/sample-x-advisor/events/{eventId}/";
    foreach (var rel in new[] { prefix + "input.txt", prefix + "decision-1.json", prefix + "result-1.json", prefix + "decision-2.json", prefix + "result-2.json" })
    {
        var shown = await GitProcess.RequiredAsync(remote, "show", "main:" + rel);
        Require(!string.IsNullOrWhiteSpace(shown), "Missing published artifact: " + rel);
    }
    var updatedState = await GitProcess.RequiredAsync(remote, "show", "main:bots/sample-x-advisor/state.md");
    Require(updatedState.Contains("@example_dev", StringComparison.Ordinal), "Expected state.md memory update on remote.");
    var history = await GitProcess.RequiredAsync(remote, "show", "main:bots/sample-x-advisor/history.md");
    Require(history.Contains("delivery_reference: sample-demo-msg-001", StringComparison.Ordinal), "Expected delivery confirmation in history.md.");

    var summary = new JsonObject
    {
        ["status"] = "SAMPLE_X_SEARCH_DEMO_OK",
        ["bot_id"] = "sample-x-advisor",
        ["event_id"] = eventId,
        ["x_fetch_operation_id"] = fetchOpId,
        ["reply_operation_id"] = replyOpId,
        ["final_outcome"] = finalResult["outcome"]?.DeepClone()
    };
    Console.WriteLine(JsonHelp.Write(summary));
    return 0;
}
finally
{
    if (Directory.Exists(tempRoot))
    {
        foreach (var file in Directory.EnumerateFiles(tempRoot, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(tempRoot, true);
    }
}

static string FindSampleRoot()
{
    var dir = new DirectoryInfo(Environment.CurrentDirectory);
    while (dir is not null)
    {
        if (Directory.Exists(Path.Combine(dir.FullName, "samples", "x-search-demo")))
            return dir.FullName;
        dir = dir.Parent;
    }
    throw new InvalidOperationException("Run this sample from the grok_bot_agent_harness repository root (samples/x-search-demo not found).");
}

static void CopyDirectory(string source, string destination)
{
    Directory.CreateDirectory(destination);
    foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, dir)));
    foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
    {
        var destFile = Path.Combine(destination, Path.GetRelativePath(source, file));
        Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
        File.Copy(file, destFile, overwrite: true);
    }
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("Sample X search demo failed: " + message);
}
