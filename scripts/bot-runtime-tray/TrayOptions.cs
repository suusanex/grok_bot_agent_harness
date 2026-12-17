using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace BotRuntimeTray;

internal sealed record TrayLaunchOptions(
    string Title,
    string ExePath,
    string WorkingDirectory,
    string LogDirectory,
    string? DataRoot,
    IReadOnlyList<string> ChildArguments,
    bool AutoStart,
    int MaxAutoRestarts)
{
    public static string Usage() =>
        "Usage: Run-BotRuntimeTray.exe [--exe <path>] [--working-dir <dir>] [--log-dir <dir>] [--title <text>] [--no-auto-start] [--max-auto-restarts <0..20>] -- <child-args...>";

    public static TrayLaunchOptions Parse(string[] rawArgs, string? baseDirOverride = null, string? currentDirOverride = null)
    {
        string title = "BotRuntime Tray";
        string? exeOverride = null;
        string? workingDirOverride = null;
        string? logDirOverride = null;
        bool autoStart = true;
        int maxAutoRestarts = 3;
        var childArgs = new List<string>();
        bool passthroughOnly = false;

        for (int i = 0; i < rawArgs.Length; i++)
        {
            var arg = rawArgs[i];
            if (passthroughOnly)
            {
                childArgs.Add(arg);
                continue;
            }
            if (arg == "--")
            {
                passthroughOnly = true;
                continue;
            }
            if (arg == "--title")
            {
                title = RequireValue(rawArgs, ref i, "--title");
                continue;
            }
            if (arg == "--exe")
            {
                exeOverride = RequireValue(rawArgs, ref i, "--exe");
                continue;
            }
            if (arg == "--working-dir")
            {
                workingDirOverride = RequireValue(rawArgs, ref i, "--working-dir");
                continue;
            }
            if (arg == "--log-dir")
            {
                logDirOverride = RequireValue(rawArgs, ref i, "--log-dir");
                continue;
            }
            if (arg == "--no-auto-start")
            {
                autoStart = false;
                continue;
            }
            if (arg == "--max-auto-restarts")
            {
                var raw = RequireValue(rawArgs, ref i, "--max-auto-restarts");
                if (!int.TryParse(raw, out maxAutoRestarts) || maxAutoRestarts < 0 || maxAutoRestarts > 20)
                {
                    throw new ArgumentException("--max-auto-restarts must be an integer between 0 and 20.");
                }
                continue;
            }
            throw new ArgumentException($"Unknown option '{arg}'. Place child arguments after '--'.");
        }

        if (!passthroughOnly || childArgs.Count == 0)
        {
            throw new ArgumentException("Child command arguments are required after '--'.");
        }

        var currentDir = currentDirOverride ?? Environment.CurrentDirectory;
        var baseDir = baseDirOverride ?? AppContext.BaseDirectory;

        var repoRoot = FindRepoRoot(workingDirOverride, currentDir, baseDir);
        var workingDir = !string.IsNullOrWhiteSpace(workingDirOverride)
            ? Path.GetFullPath(workingDirOverride)
            : (repoRoot ?? Path.GetFullPath(currentDir));

        var exePath = ResolveExePath(exeOverride, baseDir, workingDir);
        var rawDataRoot = ExtractFlagValue(childArgs, "--data-root");
        var resolvedDataRoot = string.IsNullOrWhiteSpace(rawDataRoot)
            ? null
            : Path.GetFullPath(rawDataRoot, workingDir);
        var logDir = ResolveLogDirectory(logDirOverride, resolvedDataRoot, workingDir);

        return new TrayLaunchOptions(
            Title: title,
            ExePath: exePath,
            WorkingDirectory: workingDir,
            LogDirectory: logDir,
            DataRoot: resolvedDataRoot,
            ChildArguments: childArgs,
            AutoStart: autoStart,
            MaxAutoRestarts: maxAutoRestarts);
    }

    public static string? ExtractFlagValue(IReadOnlyList<string> args, string flag)
    {
        for (int i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.Ordinal))
            {
                return args[i + 1];
            }
        }
        return null;
    }

    private static string RequireValue(string[] args, ref int index, string flag)
    {
        if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]))
        {
            throw new ArgumentException($"Missing value for {flag}.");
        }
        return args[++index];
    }

    private static string? FindRepoRoot(string? explicitWorkingDir, string currentDir, string baseDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitWorkingDir))
        {
            return null;
        }
        foreach (var seed in new[] { currentDir, baseDir })
        {
            var dir = new DirectoryInfo(Path.GetFullPath(seed));
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "bots", "catalog.json")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
        }
        return null;
    }

    private static string ResolveExePath(string? explicitExe, string baseDir, string workingDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitExe))
        {
            return Path.GetFullPath(explicitExe);
        }
        var candidates = new[]
        {
            Path.Combine(baseDir, "Run-BotRuntime.exe"),
            Path.Combine(workingDir, "scripts", "bin", "dot-runtime", "Run-BotRuntime.exe"),
            Path.Combine(workingDir, "harness", "scripts", "bin", "dot-runtime", "Run-BotRuntime.exe")
        };
        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }
        return Path.GetFullPath(candidates[1]);
    }

    private static string ResolveLogDirectory(string? explicitLogDir, string? dataRoot, string workingDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitLogDir))
        {
            return Path.GetFullPath(explicitLogDir);
        }
        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            var fullDataRoot = Path.GetFullPath(dataRoot);
            var candidateLogs = Path.Combine(fullDataRoot, "logs");
            return Directory.Exists(candidateLogs) ? candidateLogs : fullDataRoot;
        }
        return Path.Combine(workingDir, "logs");
    }
}

internal static class TraySingleInstance
{
    public static Mutex TryAcquire(TrayLaunchOptions options, out bool acquired)
    {
        var key = ComputeInstanceMutexName(options);
        var mutex = new Mutex(initiallyOwned: true, name: key, createdNew: out acquired);
        return mutex;
    }

    public static string ComputeInstanceMutexName(TrayLaunchOptions options)
    {
        var payload = string.Join("\n",
            options.ExePath.ToLowerInvariant(),
            options.WorkingDirectory.ToLowerInvariant(),
            string.Join("\0", options.ChildArguments));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))[..16];
        return $"Local\\BotRuntimeTray-{hash}";
    }
}

internal static class TrayRestartPolicy
{
    private static readonly int[] BackoffSeconds = [2, 5, 15, 30];

    public static bool ShouldResetAttempts(DateTimeOffset? startedAtUtc, DateTimeOffset exitedAtUtc)
        => startedAtUtc is not null && (exitedAtUtc - startedAtUtc.Value) >= TimeSpan.FromSeconds(60);

    public static TimeSpan? GetNextDelay(int currentAttempt, int maxAutoRestarts)
    {
        if (currentAttempt >= maxAutoRestarts)
        {
            return null;
        }
        var index = Math.Clamp(currentAttempt, 0, BackoffSeconds.Length - 1);
        return TimeSpan.FromSeconds(BackoffSeconds[index]);
    }
}

internal static class TrayConsoleHelper
{
    private const uint AttachParentProcess = 0xFFFFFFFF;
    private const uint MbOk = 0x00000000;
    private const uint MbIconError = 0x00000010;
    private const uint MbSetForeground = 0x00010000;
    private const uint MbTopMost = 0x00040000;

    internal static Action<string, string>? ErrorDialogOverride { get; set; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint hWnd, string text, string caption, uint type);

    public static void AttachParentConsoleIfInteractive()
    {
        if (!Console.IsOutputRedirected)
        {
            AttachConsole(AttachParentProcess);
        }
    }

    public static void NotifyFatalError(string title, string message, string prefix = "BOT_RUNTIME_TRAY_FATAL")
    {
        AttachParentConsoleIfInteractive();
        Console.Error.WriteLine($"{prefix}: {message}");

        if (ErrorDialogOverride is not null)
        {
            ErrorDialogOverride(title, message);
            return;
        }

        if (!Console.IsErrorRedirected)
        {
            try
            {
                _ = MessageBoxW(0, message, title, MbOk | MbIconError | MbSetForeground | MbTopMost);
            }
            catch
            {
                // Ignore UI dialog failures during shutdown.
            }
        }
    }
}
