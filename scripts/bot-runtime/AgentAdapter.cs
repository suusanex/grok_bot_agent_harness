using System.Diagnostics;
using System.Text;
using System.Text.Json;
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
        LaunchGrokAsync(workDirectory, null, null, null);

    public static async Task<AgentRun> LaunchConfiguredAgentAsync(AgentProfile profile, string workspaceDirectory, string promptPath)
    {
        var start = DirectCliStart(profile.Provider, workspaceDirectory);
        foreach (var arg in BuildConfiguredAgentArguments(profile, workspaceDirectory))
            start.ArgumentList.Add(arg);

        return await CaptureAsync(start, LaunchTimeout, await File.ReadAllTextAsync(promptPath, Utf8));
    }

    internal static string[] BuildConfiguredAgentArguments(AgentProfile profile, string workspaceDirectory)
    {
        var args = new List<string>();
        if (profile.Provider == "codex")
        {
            args.AddRange(["exec", "-C", workspaceDirectory, "--json", "--ephemeral"]);
            AddOption(args, "--model", profile.Model);
            AddOption(args, "--effort", profile.ReasoningEffort);
        }
        else if (profile.Provider == "github-copilot")
        {
            args.AddRange(["--output-format", "json"]);
            AddOption(args, "--model", profile.Model);
            AddOption(args, "--reasoning-effort", profile.ReasoningEffort);
        }
        else
        {
            throw new RuntimeFailure("agent_config", "Unsupported configured agent provider: " + profile.Provider);
        }
        return args.ToArray();
    }

    public static bool IsQuotaRejectedBeforeWork(string provider, AgentRun run)
    {
        // stderr carries human-readable progress for both CLIs, so only the stdout JSONL event stream is judged.
        if (run.ExitCode == 0 || run.TimedOut || provider is not ("codex" or "github-copilot")) return false;
        var rejected = false;
        foreach (var line in run.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            JsonNode? item;
            try { item = JsonNode.Parse(line); }
            catch (JsonException) { continue; }
            if (item is not JsonObject json || json["type"] is not JsonValue kind || !kind.TryGetValue<string>(out var type))
                continue;
            if (provider == "codex")
            {
                if (type.StartsWith("item.", StringComparison.Ordinal)) return false;
                var message = type switch
                {
                    "turn.failed" => (json["error"] as JsonObject)?["message"],
                    "error" => json["message"],
                    _ => null
                };
                if (message is JsonValue text && text.TryGetValue<string>(out var value) && IsCodexUsageLimitMessage(value))
                    rejected = true;
            }
            else
            {
                if (type.StartsWith("tool.", StringComparison.Ordinal) || type.StartsWith("assistant.message", StringComparison.Ordinal))
                    return false;
                if (type == "session.error" && json["data"] is JsonObject data
                    && data["errorType"] is JsonValue errorType && errorType.TryGetValue<string>(out var category) && category == "quota")
                    rejected = true;
            }
        }
        return rejected;
    }

    // Codex exec JSONL exposes only the Display text of its typed UsageLimitReached error.
    private static bool IsCodexUsageLimitMessage(string message)
    {
        var text = message.TrimStart().Replace('\u2019', '\'');
        return text.StartsWith("You've hit your usage limit", StringComparison.Ordinal);
    }

    private static void AddOption(List<string> args, string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        args.Add(name);
        args.Add(value);
    }

    private static ProcessStartInfo DirectCliStart(string provider, string workspaceDirectory)
    {
        var command = provider == "codex" ? "codex" : "copilot";
        string executable = command;
        var prefixArgs = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            var pathEntries = (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(entry => entry.Trim('"'));
            if (provider == "codex")
            {
                var shim = pathEntries.Select(entry => Path.Combine(entry, "codex.ps1")).FirstOrDefault(File.Exists);
                if (shim is not null)
                {
                    executable = "pwsh";
                    prefixArgs.AddRange(["-NoProfile", "-NonInteractive", "-File", shim]);
                }
                else
                {
                    executable = pathEntries.Select(entry => Path.Combine(entry, "codex.exe")).FirstOrDefault(File.Exists)
                        ?? throw new RuntimeFailure("agent_exit", "codex CLI is missing from PATH.");
                }
            }
            else
            {
                var exe = pathEntries.Select(entry => Path.Combine(entry, "copilot.exe")).FirstOrDefault(File.Exists);
                var shim = exe is null ? pathEntries.Select(entry => Path.Combine(entry, "copilot.ps1")).FirstOrDefault(File.Exists) : null;
                if (exe is not null)
                {
                    executable = exe;
                }
                else if (shim is not null)
                {
                    executable = "pwsh";
                    prefixArgs.AddRange(["-NoProfile", "-NonInteractive", "-File", shim]);
                }
                else
                {
                    throw new RuntimeFailure("agent_exit", "GitHub Copilot CLI is missing from PATH.");
                }
            }
        }

        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workspaceDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8
        };
        foreach (var arg in prefixArgs) start.ArgumentList.Add(arg);
        return start;
    }

    public static string BuildRuntimeCommand()
    {
        var exePath = Environment.ProcessPath;
        var exeName = string.IsNullOrEmpty(exePath) ? "" : Path.GetFileNameWithoutExtension(exePath);
        static string FormatArg(string path) => path.Contains(' ', StringComparison.Ordinal) ? $"\"{path}\"" : path;
        if (!string.IsNullOrEmpty(exePath) && !string.Equals(exeName, "dotnet", StringComparison.OrdinalIgnoreCase))
            return FormatArg(exePath);
#pragma warning disable IL3000
        var asmLocation = typeof(AgentAdapter).Assembly.Location;
#pragma warning restore IL3000
        if (!string.IsNullOrEmpty(asmLocation) && File.Exists(asmLocation))
            return $"dotnet exec {FormatArg(asmLocation)}";
        return $"dotnet run --file {FormatArg(Path.GetFullPath("harness/scripts/Run-BotRuntime.cs"))} --";
    }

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

    public static async Task<AgentRun> LaunchOpenClawAsync(
        string workspaceDirectory,
        string promptPath,
        string sessionKey,
        string openclawAgent,
        string? model,
        int? timeoutSeconds,
        Func<ProcessStartInfo, TimeSpan, Task<AgentRun>>? capture = null)
    {
        const int maxMessageBytes = 4 * 1024 * 1024;
        var messageBytes = new FileInfo(promptPath).Length;
        if (messageBytes > maxMessageBytes)
            return new AgentRun(-1, "", $"Gateway message requires {messageBytes} bytes (maximum {maxMessageBytes}).", false);

        var start = capture is null ? OpenClawStart(workspaceDirectory) : new ProcessStartInfo { WorkingDirectory = workspaceDirectory };
        foreach (var arg in new[] { "agent", "--agent", openclawAgent, "--session-key", sessionKey, "--json" })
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
        start.ArgumentList.Add("--message-file");
        start.ArgumentList.Add(promptPath);
        var deadline = timeoutSeconds.HasValue ? TimeSpan.FromSeconds(timeoutSeconds.Value + 15) : LaunchTimeout;
        return capture is not null
            ? await capture(start, deadline)
            : await CaptureOpenClawAsync(start, deadline);
    }

    internal static bool TryParseCompletedGatewayJson(string text, out bool isSuccess)
    {
        isSuccess = false;
        var trimmed = text.Trim();
        if (!trimmed.StartsWith('{') || !trimmed.EndsWith('}')) return false;
        try
        {
            if (JsonNode.Parse(trimmed) is not JsonObject obj) return false;
            if (!obj.ContainsKey("status") && !obj.ContainsKey("ok")) return false;
            isSuccess = string.Equals(obj["status"]?.ToString(), "ok", StringComparison.Ordinal)
                || (obj["ok"] is JsonValue okVal && okVal.TryGetValue<bool>(out var okBool) && okBool);
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    public static async Task<AgentRun> LaunchGrokAsync(string workDirectory, string? promptFile, string? sessionId = null, int? maxTurns = null)
    {
        var promptPath = promptFile ?? Path.Combine(workDirectory, "prompt.md");
        var runtimeId = "bot-runtime-agent-" + Guid.NewGuid().ToString("N");
        var leaderSocket = Path.Combine(Path.GetTempPath(), runtimeId + ".sock");
        var debugFile = Path.Combine(Path.GetTempPath(), runtimeId + ".log");
        var start = GrokStartInfo(workDirectory, promptPath, leaderSocket, debugFile, sessionId, maxTurns);
        var run = await CaptureAsync(start, LaunchTimeout);
        TryDelete(leaderSocket);
        TryDelete(debugFile);
        if (run.ExitCode == 0 && !run.Stdout.Contains("grok-4.7", StringComparison.Ordinal))
            return run with { ExitCode = -2, Stderr = run.Stderr + Environment.NewLine + "stdout did not record model grok-4.7" };
        return run;
    }

    internal static ProcessStartInfo GrokStartInfo(string workDirectory, string promptPath,
        string leaderSocket, string debugFile, int? maxTurns = null) =>
        GrokStartInfo(workDirectory, promptPath, leaderSocket, debugFile, null, maxTurns);

    internal static ProcessStartInfo GrokStartInfo(string workDirectory, string promptPath,
        string leaderSocket, string debugFile, string? sessionId, int? maxTurns)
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
            "--session-id", string.IsNullOrWhiteSpace(sessionId) ? Guid.NewGuid().ToString("D") : sessionId,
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

    private static async Task<AgentRun> CaptureOpenClawAsync(ProcessStartInfo start, TimeSpan deadline)
    {
        using var process = Process.Start(start) ?? throw new RuntimeFailure("agent_exit", "agent process did not start.");
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var reading = new CancellationTokenSource();
        var jsonCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task CaptureOut()
        {
            var chars = new char[4096];
            try
            {
                int count;
                while ((count = await process.StandardOutput.ReadAsync(chars.AsMemory(), reading.Token)) > 0)
                {
                    string snapshot;
                    lock (stdout)
                    {
                        stdout.Append(chars, 0, count);
                        snapshot = stdout.ToString();
                    }
                    if (!jsonCompleted.Task.IsCompleted && TryParseCompletedGatewayJson(snapshot, out var ok))
                        jsonCompleted.TrySetResult(ok);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        }

        async Task CaptureErr()
        {
            var chars = new char[4096];
            try
            {
                int count;
                while ((count = await process.StandardError.ReadAsync(chars.AsMemory(), reading.Token)) > 0)
                    lock (stderr) stderr.Append(chars, 0, count);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        }

        var output = Task.WhenAll(CaptureOut(), CaptureErr());
        var timedOut = false;
        var exitCodeFromJson = (int?)null;
        var killedAfterJson = false;
        using var timeout = new CancellationTokenSource(deadline);
        var waitExit = process.WaitForExitAsync(timeout.Token);
        var first = await Task.WhenAny(waitExit, jsonCompleted.Task);
        if (first == jsonCompleted.Task)
        {
            var jsonOk = await jsonCompleted.Task;
            exitCodeFromJson = jsonOk ? 0 : 1;
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await waitExit.WaitAsync(grace.Token); }
            catch (OperationCanceledException)
            {
                killedAfterJson = true;
                try { process.Kill(true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                reading.Cancel();
            }
        }
        else
        {
            try { await waitExit; }
            catch (OperationCanceledException)
            {
                timedOut = true;
                try { process.Kill(true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }

        try { await output.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException)
        {
            if (exitCodeFromJson is null) timedOut = true;
            reading.Cancel();
        }
        catch (OperationCanceledException) { }

        string capturedOut, capturedError;
        lock (stdout) capturedOut = stdout.ToString();
        lock (stderr) capturedError = stderr.ToString();
        var exitCode = process.HasExited ? process.ExitCode : -1;
        if (exitCodeFromJson is int jsonExit)
            exitCode = jsonExit != 0 || killedAfterJson ? jsonExit : exitCode;
        else if (exitCode == 0 && TryParseCompletedGatewayJson(capturedOut, out var parsedOk) && !parsedOk)
            exitCode = 1;
        return new AgentRun(exitCode, capturedOut, capturedError, timedOut);
    }

    private static async Task<AgentRun> CaptureAsync(ProcessStartInfo start, TimeSpan deadline, string? standardInput = null)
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
        string? inputError = null;
        async Task WriteInputAsync()
        {
            try
            {
                await process.StandardInput.WriteAsync(standardInput!.AsMemory());
                await process.StandardInput.FlushAsync();
            }
            catch (IOException ex)
            {
                inputError = "Prompt pipe closed before input was fully written: " + ex.Message;
            }
            finally
            {
                process.StandardInput.Close();
            }
        }
        var input = standardInput is null ? Task.CompletedTask : WriteInputAsync();
        var timedOut = false;
        using var timeout = new CancellationTokenSource(deadline);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            timedOut = true;
            try { process.Kill(true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        try { await input.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException)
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
        if (inputError is not null) capturedError += Environment.NewLine + inputError;
        var exitCode = process.HasExited ? process.ExitCode : -1;
        if (inputError is not null && exitCode == 0) exitCode = -1;
        return new AgentRun(exitCode, capturedOut, capturedError, timedOut);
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
