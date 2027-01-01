using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace BotRuntime;

sealed record AgentTargetSpec(
    string Agent,
    string? Model = null,
    string? ReasoningEffort = null,
    bool? Fast = null)
{
    public JsonObject ToJson()
    {
        var obj = new JsonObject { ["agent"] = Agent };
        if (!string.IsNullOrWhiteSpace(Model)) obj["model"] = Model;
        if (!string.IsNullOrWhiteSpace(ReasoningEffort)) obj["reasoning_effort"] = ReasoningEffort;
        if (Fast.HasValue) obj["fast"] = Fast.Value;
        return obj;
    }

    public static AgentTargetSpec FromJson(JsonObject obj, string context)
    {
        var agent = JsonHelp.RequiredString(obj, "agent");
        var model = JsonHelp.OptionalString(obj, "model");
        if (string.IsNullOrWhiteSpace(model)) model = null;
        var effort = JsonHelp.OptionalString(obj, "reasoning_effort");
        if (string.IsNullOrWhiteSpace(effort)) effort = null;
        bool? fast = null;
        if (obj.TryGetPropertyValue("fast", out var fastNode) && fastNode is not null)
        {
            if (fastNode is not JsonValue fv || !fv.TryGetValue<bool>(out var flag))
                throw new RuntimeFailure("config_invalid", $"{context}.fast must be a boolean.");
            fast = flag;
        }
        return new AgentTargetSpec(agent, model, effort, fast);
    }
}

sealed record ResolvedExecutionTargets(AgentTargetSpec Primary, AgentTargetSpec? Secondary)
{
    public JsonObject ToJson() => new()
    {
        ["primary"] = Primary.ToJson(),
        ["secondary"] = Secondary?.ToJson()
    };
}

sealed record ExecutionConfig(
    string FacadeCli,
    int? TimeoutSeconds,
    string? RepositoryPath,
    string Branch,
    AgentTargetSpec DefaultPrimary,
    AgentTargetSpec? DefaultSecondary,
    IReadOnlyDictionary<string, BotExecutionOverride> Bots)
{
    public ResolvedExecutionTargets ResolveForBot(string botId)
    {
        if (!Bots.TryGetValue(botId, out var botOverride))
            return new ResolvedExecutionTargets(DefaultPrimary, DefaultSecondary);
        var primary = botOverride.Primary ?? DefaultPrimary;
        var secondary = botOverride.HasSecondaryOverride ? botOverride.Secondary : DefaultSecondary;
        return new ResolvedExecutionTargets(primary, secondary);
    }

    public static ExecutionConfig Load(string path, IReadOnlyDictionary<string, string>? flagOverrides = null)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new RuntimeFailure("config_invalid", "Execution config file not found: " + fullPath);
        JsonObject root;
        try
        {
            root = JsonHelp.ParseObject(File.ReadAllText(fullPath, new UTF8Encoding(false)));
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or RuntimeFailure)
        {
            throw new RuntimeFailure("config_invalid", "Malformed execution config JSON: " + ex.Message);
        }

        var configDir = Path.GetDirectoryName(fullPath)!;
        string? ResolveOptionalPath(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            return Path.IsPathRooted(raw) ? Path.GetFullPath(raw) : Path.GetFullPath(Path.Combine(configDir, raw));
        }

        var facadeCli = flagOverrides is not null && flagOverrides.TryGetValue("facade-cli", out var cliOverride) && !string.IsNullOrWhiteSpace(cliOverride)
            ? cliOverride
            : JsonHelp.OptionalString(root, "facade_cli");
        if (string.IsNullOrWhiteSpace(facadeCli))
            throw new RuntimeFailure("config_invalid", "Execution config requires facade_cli (or --facade-cli).");

        int? timeoutSeconds = null;
        if (root.TryGetPropertyValue("timeout_seconds", out var tNode) && tNode is not null)
        {
            if (tNode is not JsonValue tv || !tv.TryGetValue<int>(out var parsed) || parsed < 1 || parsed > 86400)
                throw new RuntimeFailure("config_invalid", "timeout_seconds must be an integer between 1 and 86400.");
            timeoutSeconds = parsed;
        }
        if (flagOverrides is not null && flagOverrides.TryGetValue("timeout-seconds", out var tOverride) && !string.IsNullOrWhiteSpace(tOverride))
        {
            if (!int.TryParse(tOverride, out var parsed) || parsed < 1 || parsed > 86400)
                throw new RuntimeFailure("usage", "--timeout-seconds must be an integer between 1 and 86400.");
            timeoutSeconds = parsed;
        }

        var repoPath = flagOverrides is not null && flagOverrides.TryGetValue("repo", out var repoOverride) && !string.IsNullOrWhiteSpace(repoOverride)
            ? Path.GetFullPath(repoOverride)
            : ResolveOptionalPath(JsonHelp.OptionalString(root, "repository_path"));

        var branch = flagOverrides is not null && flagOverrides.TryGetValue("branch", out var branchOverride) && !string.IsNullOrWhiteSpace(branchOverride)
            ? branchOverride
            : JsonHelp.OptionalString(root, "branch");
        if (string.IsNullOrWhiteSpace(branch)) branch = "main";

        var defaultObj = root["default"] as JsonObject
            ?? throw new RuntimeFailure("config_invalid", "Execution config requires a 'default' object.");
        var primaryObj = defaultObj["primary"] as JsonObject
            ?? throw new RuntimeFailure("config_invalid", "Execution config default.primary must be an object.");
        var defaultPrimary = AgentTargetSpec.FromJson(primaryObj, "default.primary");
        AgentTargetSpec? defaultSecondary = null;
        if (defaultObj.TryGetPropertyValue("secondary", out var secNode) && secNode is not null)
        {
            var secObj = secNode as JsonObject
                ?? throw new RuntimeFailure("config_invalid", "Execution config default.secondary must be an object or null.");
            defaultSecondary = AgentTargetSpec.FromJson(secObj, "default.secondary");
        }

        var bots = new Dictionary<string, BotExecutionOverride>(StringComparer.Ordinal);
        if (root.TryGetPropertyValue("bots", out var botsNode) && botsNode is not null)
        {
            if (botsNode is not JsonObject botsObj)
                throw new RuntimeFailure("config_invalid", "Execution config 'bots' must be an object.");
            foreach (var pair in botsObj)
            {
                var entry = pair.Value as JsonObject
                    ?? throw new RuntimeFailure("config_invalid", $"Execution config bots.{pair.Key} must be an object.");
                AgentTargetSpec? botPrimary = null;
                if (entry.TryGetPropertyValue("primary", out var bpNode) && bpNode is not null)
                {
                    var bpObj = bpNode as JsonObject
                        ?? throw new RuntimeFailure("config_invalid", $"Execution config bots.{pair.Key}.primary must be an object or null.");
                    botPrimary = AgentTargetSpec.FromJson(bpObj, $"bots.{pair.Key}.primary");
                }
                var hasSec = entry.TryGetPropertyValue("secondary", out var bsNode);
                AgentTargetSpec? botSecondary = null;
                if (hasSec && bsNode is not null)
                {
                    var bsObj = bsNode as JsonObject
                        ?? throw new RuntimeFailure("config_invalid", $"Execution config bots.{pair.Key}.secondary must be an object or null.");
                    botSecondary = AgentTargetSpec.FromJson(bsObj, $"bots.{pair.Key}.secondary");
                }
                bots[pair.Key] = new BotExecutionOverride(botPrimary, hasSec, botSecondary);
            }
        }

        return new ExecutionConfig(facadeCli, timeoutSeconds, repoPath, branch, defaultPrimary, defaultSecondary, bots);
    }
}

sealed record BotExecutionOverride(AgentTargetSpec? Primary, bool HasSecondaryOverride, AgentTargetSpec? Secondary);

sealed record FacadeRunInput(
    string FacadeCli,
    AgentTargetSpec Target,
    string Prompt,
    string WorkingDirectory,
    string? SessionId,
    bool AutoApprove,
    int? TimeoutSeconds);

sealed record FacadeFailure(
    string Kind,
    string Summary,
    int? ExitCode = null,
    string? RunId = null,
    string? EventsLogPath = null,
    string? TextLogPath = null,
    string? WorkState = null);

sealed record FacadeRecovery(string Status, string? SessionId, string? BindingSource, string? Reason);

sealed record FacadeRunOutcome(
    string Status,
    int ProcessExitCode,
    string? SessionId,
    string? OutputText,
    string? RunId,
    string? EventsLogPath,
    string? TextLogPath,
    FacadeFailure? Failure,
    FacadeRecovery? Recovery,
    string? Error,
    string RawStdout,
    string RawStderr);

static class FacadeClient
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static JsonObject BuildRequestJson(FacadeRunInput input)
    {
        var req = new JsonObject
        {
            ["agent"] = input.Target.Agent,
            ["prompt"] = input.Prompt,
            ["working_directory"] = input.WorkingDirectory,
            ["auto_approve"] = input.AutoApprove
        };
        if (!string.IsNullOrWhiteSpace(input.SessionId)) req["session_id"] = input.SessionId;
        if (!string.IsNullOrWhiteSpace(input.Target.Model)) req["model"] = input.Target.Model;
        if (!string.IsNullOrWhiteSpace(input.Target.ReasoningEffort)) req["reasoning_effort"] = input.Target.ReasoningEffort;
        if (input.Target.Fast.HasValue) req["fast"] = input.Target.Fast.Value;
        if (input.TimeoutSeconds.HasValue) req["timeout_seconds"] = input.TimeoutSeconds.Value;
        return req;
    }

    public static async Task<FacadeRunOutcome> RunAsync(FacadeRunInput input, CancellationToken cancellationToken = default)
    {
        var start = new ProcessStartInfo(input.FacadeCli)
        {
            WorkingDirectory = input.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom
        };

        Process? process;
        try
        {
            process = Process.Start(start);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return new FacadeRunOutcome(
                "failed",
                -1,
                null,
                null,
                null,
                null,
                null,
                new FacadeFailure("process_start_failed", RedactShort("Failed to start Facade CLI: " + ex.Message), WorkState: "not_started"),
                null,
                "Failed to start Facade CLI.",
                "",
                ex.Message);
        }

        if (process is null)
        {
            return new FacadeRunOutcome(
                "failed",
                -1,
                null,
                null,
                null,
                null,
                null,
                new FacadeFailure("process_start_failed", "Facade CLI process did not start.", WorkState: "not_started"),
                null,
                "Facade CLI process did not start.",
                "",
                "");
        }

        using (process)
        {
            var payload = BuildRequestJson(input).ToJsonString();
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            try
            {
                await process.StandardInput.WriteAsync(payload.AsMemory(), cancellationToken);
                await process.StandardInput.FlushAsync(cancellationToken);
            }
            catch (IOException)
            {
                // 子プロセスが早期終了した場合は stdout/stderr の応答をそのまま解釈する。
            }
            finally
            {
                try { process.StandardInput.Close(); } catch (IOException) { }
            }

            await process.WaitForExitAsync(cancellationToken);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            return ParseOutcome(process.ExitCode, stdout, stderr);
        }
    }

    internal static FacadeRunOutcome ParseOutcome(int exitCode, string stdout, string stderr)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return new FacadeRunOutcome(
                "failed",
                exitCode,
                null,
                null,
                null,
                null,
                null,
                new FacadeFailure("output_parse_failed", RedactShort($"Facade CLI exited with code {exitCode} without JSON output."), exitCode, WorkState: null),
                null,
                "Facade CLI returned empty stdout.",
                stdout,
                stderr);
        }

        JsonObject root;
        try
        {
            root = JsonHelp.ParseObject(stdout.Trim());
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or RuntimeFailure)
        {
            return new FacadeRunOutcome(
                "failed",
                exitCode,
                null,
                null,
                null,
                null,
                null,
                new FacadeFailure("output_parse_failed", RedactShort($"Facade CLI returned invalid JSON (exit {exitCode})."), exitCode, WorkState: null),
                null,
                "Facade CLI returned invalid JSON.",
                stdout,
                stderr);
        }

        var status = JsonHelp.OptionalString(root, "status") ?? "failed";
        var error = JsonHelp.OptionalString(root, "error");
        string? sessionId = null, outputText = null, runId = null, eventsPath = null, textPath = null;
        if (root["result"] is JsonObject resObj)
        {
            sessionId = JsonHelp.OptionalString(resObj, "sessionId");
            outputText = JsonHelp.OptionalString(resObj, "outputText");
            runId = JsonHelp.OptionalString(resObj, "runId");
            eventsPath = JsonHelp.OptionalString(resObj, "eventsLogPath");
            textPath = JsonHelp.OptionalString(resObj, "textLogPath");
        }

        FacadeFailure? failure = null;
        if (root["failure"] is JsonObject failObj)
        {
            int? fExit = failObj["exitCode"] is JsonValue ev && ev.TryGetValue<int>(out var ec) ? ec : null;
            failure = new FacadeFailure(
                JsonHelp.OptionalString(failObj, "kind") ?? "internal_error",
                RedactShort(JsonHelp.OptionalString(failObj, "summary") ?? error ?? "Facade run failed."),
                fExit,
                JsonHelp.OptionalString(failObj, "runId"),
                JsonHelp.OptionalString(failObj, "eventsLogPath"),
                JsonHelp.OptionalString(failObj, "textLogPath"),
                JsonHelp.OptionalString(failObj, "workState"));
        }

        FacadeRecovery? recovery = null;
        if (root["recovery"] is JsonObject recObj)
        {
            recovery = new FacadeRecovery(
                JsonHelp.OptionalString(recObj, "status") ?? "unavailable",
                JsonHelp.OptionalString(recObj, "sessionId"),
                JsonHelp.OptionalString(recObj, "bindingSource"),
                JsonHelp.OptionalString(recObj, "reason"));
        }

        return new FacadeRunOutcome(
            status,
            exitCode,
            sessionId,
            outputText,
            runId,
            eventsPath,
            textPath,
            failure,
            recovery,
            error is null ? null : RedactShort(error),
            stdout,
            stderr);
    }

    internal static string RedactShort(string text)
    {
        var single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        single = System.Text.RegularExpressions.Regex.Replace(
            single,
            @"(?i)(bearer\s+|token[=:\s]+|api[_-]?key[=:\s]+|secret[=:\s]+|password[=:\s]+)[^\s""',;]+",
            "$1[REDACTED]");
        return single.Length <= 300 ? single : single[..300];
    }
}
