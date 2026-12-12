using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace BotRuntime;

sealed record AgentRun(int ExitCode, string Stdout, string Stderr, bool TimedOut);

// 採用CLIへ固定スナップショットを渡し、生出力を残してから共通Runtimeへ判断を提出する。
static class AgentAdapter
{
    private static readonly UTF8Encoding Utf8 = new(false);
    public static readonly TimeSpan LaunchTimeout = TimeSpan.FromMinutes(6);

    public static async Task<JsonObject> JudgeAsync(RuntimeHost host, string dataRoot, string? intakeId, AcceptRequest? accept, string policyFile, Func<string, Task<AgentRun>> launch)
    {
        if (intakeId is null)
        {
            if (accept is null) throw new RuntimeFailure("usage", "Judge needs an intake or a new accept request.");
            var opened = await host.AcceptAsync(accept);
            if (opened["code"]?.GetValue<string>() != "decision_required") return opened;
            intakeId = opened["intake_id"]!.GetValue<string>();
        }
        else
        {
            RequireIntake(intakeId);
            var current = await host.ResumeAsync(intakeId);
            if (current["code"]?.GetValue<string>() != "decision_required") return current;
        }

        await host.BindPolicySnapshotAsync(intakeId, policyFile);
        var bound = await host.ResumeAsync(intakeId);
        var work = await WriteSnapshotAsync(host.Catalog, dataRoot, intakeId, bound);
        var run = await launch(work);
        var decisionPath = Path.Combine(work, "decision.json");
        var decisionJson = File.Exists(decisionPath) ? await File.ReadAllTextAsync(decisionPath, Utf8) : "";
        if (run.TimedOut)
        {
            await host.SubmitAgentDecisionAsync(intakeId, decisionJson, run.Stdout, run.Stderr, -1);
            return Blocked(intakeId, bound, "agent_timeout");
        }
        return await host.SubmitAgentDecisionAsync(intakeId, decisionJson, run.Stdout, run.Stderr, run.ExitCode);
    }

    public static Task<AgentRun> LaunchGrokAsync(string workDirectory) =>
        LaunchGrokAsync(workDirectory, null);

    private static ProcessStartInfo OpenClawStart(string workDirectory)
    {
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "pwsh" : "openclaw")
        {
            WorkingDirectory = workDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8
        };
        if (OperatingSystem.IsWindows())
        {
            var shim = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Select(dir => Path.Combine(dir.Trim('"'), "openclaw.ps1")).FirstOrDefault(File.Exists)
                ?? throw new RuntimeFailure("agent_exit", "openclaw.ps1 missing from PATH");
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-File", shim })
                start.ArgumentList.Add(arg);
        }
        return start;
    }

    public static async Task<string> RecoverGatewayDecisionAsync(string round)
    {
        var sessionPath = Path.Combine(round, "gateway-session.txt");
        if (!File.Exists(sessionPath))
            throw new RuntimeFailure("gateway_history", "No Gateway session recorded in " + round);
        var key = File.ReadAllText(sessionPath).Trim();
        var start = OpenClawStart(round);
        var parameters = new JsonObject { ["sessionKey"] = key, ["limit"] = 2 }.ToJsonString();
        foreach (var arg in new[] { "gateway", "call", "chat.history", "--params", parameters, "--json" })
            start.ArgumentList.Add(arg);
        var run = await CaptureAsync(start, TimeSpan.FromSeconds(30));
        if (run.ExitCode != 0 || run.TimedOut)
            throw new RuntimeFailure("gateway_history", run.Stderr);
        var history = JsonHelp.ParseObject(run.Stdout);
        if (history["sessionKey"]?.ToString() is string returnedKey && returnedKey != key)
            throw new RuntimeFailure("gateway_history", "Gateway returned a different session");
        if (history["messages"] is not JsonArray { Count: > 0 } messages || messages[^1] is not JsonObject last ||
            last["role"]?.ToString() != "assistant" || last["stopReason"]?.ToString() is not ("stop" or "end_turn") ||
            last["content"] is not JsonArray content)
            throw new RuntimeFailure("gateway_history", "No completed assistant response yet for " + key);
        var text = string.Concat(content.OfType<JsonObject>().Where(c => c["type"]?.ToString() == "text").Select(c => c["text"]?.ToString()));
        _ = JsonHelp.RequiredString(DecisionInput.Parse(text), "outcome");
        File.WriteAllText(Path.Combine(round, "gateway-recovered.json"), run.Stdout);
        return text;
    }

    public static async Task<AgentRun> LaunchOpenClawAsync(string workDirectory, string promptPath, string[] paths, string revision, string? model, int? timeoutSeconds,
        Func<ProcessStartInfo, TimeSpan, Task<AgentRun>>? capture = null)
    {
        var start = capture is null ? OpenClawStart(workDirectory) : new ProcessStartInfo();
        var round = Path.GetDirectoryName(promptPath)!;
        var workspace = Path.Combine(workDirectory, "workspace");
        var snapshot = new StringBuilder();
        var readSet = Path.Combine(round, "gateway-read-hashes.json");
        var included = new JsonObject();
        foreach (var path in paths)
        {
            var file = new FileInfo(PathSafety.Combine(workspace, path));
            snapshot.AppendLine($"--- {path} ({file.Length} bytes) ---");
            if (file.Length <= 64 * 1024 && snapshot.Length < 256 * 1024 && !path.StartsWith("intake/", StringComparison.Ordinal))
            {
                var text = File.ReadAllText(file.FullName);
                snapshot.AppendLine(text);
                included[path] = Hashing.Sha256(text.Replace("\r\n", "\n"));
            }
            else
                snapshot.AppendLine("本文省略。");
        }
        File.WriteAllText(readSet, included.ToJsonString());
        var message = $"""
            業務ファイルの基準は {workDirectory} 。判断は指定の項目形式でこのGateway応答に返す。判断ファイルはホストが作成する。
            {File.ReadAllText(promptPath)}
            以下は初期資料。任意の補助として、このリポジトリの判断時点 {revision} のディレクトリ一覧・ファイル本文を参照できる。
            この補助を使う場合の応答例：{"""{"git_read":{"path":".","offset":0}}"""}。path はリポジトリ相対（ルートは .）、offset は UTF-16 位置（省略時0）。再読可。
            一覧は通常は探索用。一覧の内容・網羅性自体が判断の前提なら git_read に "require_listing":true を含めると、直下の名前・種別を公開時に照合する。
            {snapshot}
            """;
        const int maxMessageBytes = 4 * 1024 * 1024;
        var agent = Environment.GetEnvironmentVariable("BOT_OPENCLAW_AGENT") ?? "daily-chat";
        var key = $"agent:{agent}:outreach-{Guid.NewGuid():N}";
        File.WriteAllText(Path.Combine(round, "gateway-session.txt"), key);
        var gatewayPrompt = Path.Combine(round, "gateway-prompt.md");
        foreach (var arg in new[] { "agent", "--agent", agent, "--session-key", key, "--json" })
            start.ArgumentList.Add(arg);
        if (model is not null)
        {
            start.ArgumentList.Add("--model");
            start.ArgumentList.Add(model);
        }
        if (timeoutSeconds.HasValue)
        {
            start.ArgumentList.Add("--timeout");
            start.ArgumentList.Add(timeoutSeconds.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        var timer = Stopwatch.StartNew();
        var requests = 0;
        start.ArgumentList.Add("--message-file");
        start.ArgumentList.Add(gatewayPrompt);
        while (true)
        {
            var bytes = Utf8.GetByteCount(message);
            if (bytes > maxMessageBytes)
                return new AgentRun(-1, "", $"Gateway message requires {bytes} UTF-8 bytes (maximum {maxMessageBytes}).", false);
            var messagePath = requests == 0 ? gatewayPrompt : Path.Combine(round, $"gateway-read-{requests}.md");
            start.ArgumentList[^1] = messagePath;
            File.WriteAllText(messagePath, message, Utf8);
            var remaining = timeoutSeconds.HasValue ? TimeSpan.FromSeconds(timeoutSeconds.Value) - timer.Elapsed : Timeout.InfiniteTimeSpan;
            if (timeoutSeconds.HasValue && remaining <= TimeSpan.Zero)
                return new AgentRun(-1, "", "Gateway judgment budget expired; inspect " + key, true);
            var run = await (capture ?? CaptureAsync)(start, remaining);
            if (run.ExitCode != 0 || run.TimedOut) return run;
            var envelope = JsonHelp.ParseObject(run.Stdout);
            if (envelope["status"]?.ToString() != "ok" || envelope["result"]?["meta"]?["aborted"]?.GetValue<bool>() == true ||
                envelope["result"]?["payloads"] is not JsonArray { Count: 1 } payloads ||
                payloads[0]?["text"]?.GetValue<string>() is not string body)
                return run;
            JsonObject? request;
            try { request = JsonNode.Parse(body) as JsonObject; }
            catch (System.Text.Json.JsonException) { return run; }
            if (request is not { Count: 1 } || (request["external_effect"] is not JsonObject && request["git_read"] is not JsonObject))
                return run;
            if (++requests > 256)
                return new AgentRun(-1, run.Stdout, "Gateway judgment exceeded its request budget", false);
            if (request["external_effect"] is JsonObject effect)
            {
                // 最終判断前の終了でも実行後の報告を残す。代行依頼や実行許可ではない。
                File.AppendAllText(Path.Combine(round, "effects.jsonl"), effect.ToJsonString() + "\n", Utf8);
                message = "外部効果の報告を記録した。既に行った操作を重ねず、同じ依頼の判断を続けてください。";
                continue;
            }
            message = await GitMaterialAsync(workspace, revision, (JsonObject)request["git_read"]!, included);
            File.WriteAllText(readSet, included.ToJsonString());
        }
    }

    private static async Task<string> GitMaterialAsync(string workspace, string revision, JsonObject read, JsonObject included)
    {
        if (read["path"] is not JsonValue name || !name.TryGetValue<string>(out var path) || path.Contains('\0'))
            return "Git資料: path にリポジトリ相対パスを指定できます。";
        var offset = 0;
        if (read["offset"] is not null &&
            (read["offset"] is not JsonValue value || !value.TryGetValue<int>(out offset) || offset < 0))
            return "Git資料: offset は0以上の整数です。";

        // 作業ツリーや移動し得る HEAD を辿らず、固定したコミットのオブジェクトだけを解決する。
        if (path != ".")
        {
            try { PathSafety.ValidateRelative(path); }
            catch (RuntimeFailure) { return "Git資料: リポジトリ相対パスではありません。"; }
        }
        var spec = revision + ":" + (path == "." ? "" : path);
        var type = await GitProcess.RunAsync(workspace, "cat-file", "-t", spec);
        if (type.Code != 0) return $"Git資料 {path}: この版に存在しないか参照できません。";
        var tree = type.Stdout.Trim() == "tree";
        var requireListing = false;
        if (read["require_listing"] is not null &&
            (read["require_listing"] is not JsonValue flag || !flag.TryGetValue<bool>(out requireListing)))
            return "Git資料: require_listing は真偽値です。";
        if (requireListing && !tree) return $"Git資料 {path}: 一覧の対象はディレクトリです。";
        var result = tree
            ? await GitProcess.ListTreeAsync(workspace, revision, path)
            : await GitProcess.RunAsync(workspace, "cat-file", "blob", spec);
        if (result.Code != 0) return $"Git資料 {path}: 本文を取得できません。";
        var content = result.Stdout;
        if (offset > content.Length || (offset < content.Length && char.IsLowSurrogate(content[offset])))
            return $"Git資料 {path}: offset が範囲外または文字の途中です。length={content.Length}";
        var end = offset + Math.Min(32768, content.Length - offset);
        if (end < content.Length && char.IsHighSurrogate(content[end - 1])) end--;
        if (!tree) included[path] = Hashing.Sha256(content.Replace("\r\n", "\n"));
        else if (requireListing) included[path] = "tree:" + Hashing.Sha256(content);
        return $"Git資料 {path} offset={offset} next={end} length={content.Length}\n" + content[offset..end];
    }

    public static async Task<AgentRun> LaunchGrokAsync(string workDirectory, string? promptFile, int? maxTurns = null)
    {
        var promptPath = promptFile ?? Path.Combine(workDirectory, "prompt.md");
        var runtimeId = "bot-runtime-agent-" + Guid.NewGuid().ToString("N");
        var leaderSocket = Path.Combine(Path.GetTempPath(), runtimeId + ".sock");
        var debugFile = Path.Combine(Path.GetTempPath(), runtimeId + ".log");
        var start = GrokStartInfo(workDirectory, promptPath, leaderSocket, debugFile, maxTurns);
        var run = await CaptureAsync(start, LaunchTimeout);
        TryDelete(leaderSocket);
        TryDelete(debugFile);
        if (run.ExitCode == 0 && !run.Stdout.Contains("grok-4.7", StringComparison.Ordinal))
            return run with { ExitCode = -2, Stderr = run.Stderr + Environment.NewLine + "stdout did not record model grok-4.7" };
        return run;
    }

    internal static ProcessStartInfo GrokStartInfo(string workDirectory, string promptPath,
        string leaderSocket, string debugFile, int? maxTurns = null)
    {
        var start = new ProcessStartInfo("grok")
        {
            WorkingDirectory = workDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8
        };
        string[] arguments =
        [
            "--cwd", workDirectory,
            "--prompt-file", promptPath,
            "--verbatim",
            "-m", "grok-4.7",
            "--reasoning-effort", "medium",
            "--output-format", "streaming-json",
            "--session-id", Guid.NewGuid().ToString("D"),
            "--leader-socket", leaderSocket,
            "--no-alt-screen",
            "--debug-file", debugFile
        ];
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (maxTurns is int turns)
        {
            start.ArgumentList.Add("--max-turns");
            start.ArgumentList.Add(turns.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        return start;
    }

    private static async Task<string> WriteSnapshotAsync(BotCatalog catalog, string dataRoot, string intakeId, JsonObject bound)
    {
        var requestId = Str(bound, "decision_request_id");
        var work = Path.Combine(dataRoot, "agent-work", requestId);
        Directory.CreateDirectory(work);
        var requestDir = Path.Combine(dataRoot, "requests", requestId);
        var intake = IntakeState.FromJson(JsonHelp.ParseObject(await File.ReadAllTextAsync(Path.Combine(dataRoot, "intakes", intakeId + ".json"), Utf8)));
        var bot = catalog.GetBot(intake.BotId);
        foreach (var resource in catalog.Readable(bot))
            await CopyIfExistsAsync(Path.Combine(requestDir, resource.ResourceId + ".txt"), Path.Combine(work, resource.ResourceId + ".md"));
        var frozenRole = await File.ReadAllTextAsync(Path.Combine(requestDir, "policy.snapshot.txt"), Utf8);
        if (!string.Equals(Hashing.Sha256(frozenRole), intake.PolicySnapshotHash, StringComparison.Ordinal))
            throw new RuntimeFailure("premise_changed", "Frozen policy snapshot does not match the decision request.");
        await File.WriteAllTextAsync(Path.Combine(work, "role.md"), frozenRole, Utf8);
        await File.WriteAllTextAsync(Path.Combine(work, "intake.txt"), intake.Text, Utf8);
        var evidence = new StringBuilder();
        foreach (var reference in intake.EvidenceRefs.Where(item => item.StartsWith("result-", StringComparison.Ordinal)))
        {
            var operationId = reference["result-".Length..];
            var operation = intake.Operations.FirstOrDefault(item => item.OperationId == operationId);
            if (operation?.ResultBody is null) continue;
            evidence.Append("operation: ").AppendLine(operationId);
            evidence.Append("capability_id: ").AppendLine(operation.CapabilityId);
            evidence.Append("arguments: ").AppendLine(operation.Arguments.ToJsonString());
            evidence.Append("status: ").AppendLine(operation.ResultStatus);
            evidence.AppendLine(operation.ResultBody);
        }
        await File.WriteAllTextAsync(Path.Combine(work, "results.md"), evidence.ToString(), Utf8);
        var request = new JsonObject
        {
            ["decision_request_id"] = requestId,
            ["context_revision"] = Str(bound, "context_revision"),
            ["policy_snapshot_hash"] = intake.PolicySnapshotHash
        };
        await File.WriteAllTextAsync(Path.Combine(work, "request.json"), JsonHelp.Write(request), Utf8);
        await File.WriteAllTextAsync(Path.Combine(work, "prompt.md"), DecisionPrompt(catalog, bot), Utf8);
        return work;
    }

    internal const string TaskBoundary = """
        本人が指定した対象・取得元・保存先・保存禁止などの条件を守る。調査・判断の手段、情報源、順序、深さ、再読や試行はあなたが決める。
        初期資料と代行操作は選択肢であり、あなたの環境のツールや権限を限定しない。代行のために他の方法を試す必要はない。
        未取得は候補ゼロ・未達・無関心の証拠ではない。代行操作の実結果と自身で得た根拠を区別し、反映や送達を未確認のまま成功としない。
        この受付の返信と記憶差分の公開はRuntimeが担当する。外部への効果は対象ごとに一度。実施済み・成否不明の操作は再実行も再依頼もせず、結果と根拠を理由に残す。
        """;

    public static string DecisionPrompt(BotCatalog catalog, BotDefinition bot)
    {
        var resources = catalog.Readable(bot);
        var memoryFiles = string.Join(" と ", resources.Select(r => r.ResourceId + ".md"));
        var resourceIds = string.Join(" か ", resources.Select(r => r.ResourceId));
        var capabilityIds = string.Join("、", bot.AllowedCapabilities());
        var readCapability = bot.Capabilities.FirstOrDefault(c => BotCatalog.AllowsRegisteredFetch(bot, c));
        var argumentRules = bot.Capabilities.Select(cap => cap switch
        {
            "notion-fetch" => "notion-fetch には target が要る。",
            "x-fetch" => "x-fetch には kind（search / bookmarks / likes）が要り、search には query、bookmarks・likes には range が要る。",
            "notion-question" => "notion-question には target と question を明示する。",
            "hatena-save" => "hatena-save には url が要る。",
            "native-reply" => "native-reply には body が要る。",
            _ => ""
        }).Where(line => line.Length > 0);
        var minimalExample = readCapability switch
        {
            "x-fetch" => """{"decision_request_id":"dr_0000000000000000","context_revision":"request.jsonの値","reason":"理由","facts":[],"memory_updates":[],"operations":[{"local_key":"fetch","capability_id":"x-fetch","arguments":{"kind":"bookmarks","range":"直近20件"}}],"continuation":"judge"}""",
            "notion-fetch" => """{"decision_request_id":"dr_0000000000000000","context_revision":"request.jsonの値","reason":"理由","facts":[],"memory_updates":[],"operations":[{"local_key":"fetch","capability_id":"notion-fetch","arguments":{"target":"確認対象の項目"}}],"continuation":"judge"}""",
            _ => """{"decision_request_id":"dr_0000000000000000","context_revision":"request.jsonの値","reason":"理由","facts":[],"memory_updates":[],"operations":[{"local_key":"reply","capability_id":"native-reply","arguments":{"body":"案内本文"}}],"continuation":"complete"}"""
        };
        return $"""
            role.md の役割で intake.txt の依頼を達成し、このディレクトリに decision.json を返す。
            {TaskBoundary}

            role.md が役割、{memoryFiles} が記憶、intake.txt が依頼、results.md が既存の結果、request.json が今回の判断要求である。

            decision.json は次のキーをすべて持つJSONオブジェクト一つにする。説明やコードフェンスは付けない。省略したキーはRuntimeが補わない。
            decision_request_id と context_revision は request.json の値をそのまま使う。reason は空にしない。
            facts、memory_updates、operations は、要素が無くても空配列にする。
            memory_updates の各要素は resource_id、before、after、sources を持つ。before は記憶ファイルにある行と完全一致させる。resource_id は {resourceIds} にする。sources には intake を入れる。既存の結果を根拠にするときは、results.md の operation に result- を付けた値も入れる。
            operations の各要素は local_key、capability_id、arguments を持つ。arguments は、引数が無くても空オブジェクトにする。capability_id は {capabilityIds} のいずれかにする。{string.Join("", argumentRules)}
            continuation は complete か judge にする。後で判断を続けるなら、返信を置かず先に操作を置き、continuation を judge にする。

            代行を選んだ場合の形式例:
            {minimalExample}

            操作が無いときは "operations": [] にする。記憶を変えないときは "memory_updates": [] にする。
            保存してよいかは role.md と intake.txt の個別指示に従う。依頼の個別指示を優先する。
            """;
    }

    private static async Task CopyIfExistsAsync(string source, string destination)
    {
        if (!File.Exists(source)) return;
        await File.WriteAllTextAsync(destination, await File.ReadAllTextAsync(source, Utf8), Utf8);
    }

    private static async Task<AgentRun> CaptureAsync(ProcessStartInfo start, TimeSpan deadline)
    {
        using var process = Process.Start(start) ?? throw new RuntimeFailure("agent_exit", "agent process did not start.");
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var reading = new CancellationTokenSource();
        async Task Capture(StreamReader reader, StringBuilder buffer)
        {
            var chars = new char[4096];
            try
            {
                int count;
                while ((count = await reader.ReadAsync(chars.AsMemory(), reading.Token)) > 0)
                    lock (buffer) buffer.Append(chars, 0, count);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        }
        var output = Task.WhenAll(Capture(process.StandardOutput, stdout), Capture(process.StandardError, stderr));
        var timedOut = false;
        using var timeout = new CancellationTokenSource(deadline);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            timedOut = true;
            try { process.Kill(true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        try { await output.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException)
        {
            timedOut = true;
            reading.Cancel();
        }
        string capturedOut, capturedError;
        lock (stdout) capturedOut = stdout.ToString();
        lock (stderr) capturedError = stderr.ToString();
        return new AgentRun(process.HasExited ? process.ExitCode : -1, capturedOut, capturedError, timedOut);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { }
    }

    private static void RequireIntake(string intakeId)
    {
        if (intakeId.Length != 19 || !intakeId.StartsWith("in_", StringComparison.Ordinal))
            throw new RuntimeFailure("invalid_id", "Unsupported id.");
    }

    private static JsonObject Blocked(string intakeId, JsonObject bound, string code) => new()
    {
        ["kind"] = "blocked",
        ["intake_id"] = intakeId,
        ["code"] = code,
        ["decision_request_id"] = bound["decision_request_id"]?.GetValue<string>(),
        ["resume"] = "stop"
    };

    private static string Str(JsonObject json, string name) => json[name]?.GetValue<string>() ?? "";
}
