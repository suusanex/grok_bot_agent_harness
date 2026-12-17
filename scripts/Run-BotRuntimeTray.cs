#!/usr/bin/env dotnet
#:package Microsoft.UI.Reactor@0.1.0-preview.18
#:property OutputType=WinExe
#:property TargetFramework=net10.0-windows10.0.22621.0
#:property UseWinUI=true
#:property WindowsPackageType=None
#:property RuntimeIdentifier=win-x64
#:property PublishAot=false

// Generic Windows system-tray supervisor for Run-BotRuntime.exe (or any resident CLI).
// Runs in the user's interactive session without allocating a console window.
// Built with Microsoft.UI.Reactor (WinUI 3 unpackaged) as a .NET File-based app (no .csproj).
//
// Publish:
//   dotnet publish scripts/Run-BotRuntimeTray.cs -o scripts/bin/dot-runtime-tray
// Self-test:
//   dotnet run --file scripts/Run-BotRuntimeTray.cs -- --self-test
// Usage:
//   Run-BotRuntimeTray.exe [--exe <path>] [--working-dir <dir>] [--log-dir <dir>] [--title <text>] [--no-auto-start] [--max-auto-restarts <n>] -- <child-args...>

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Microsoft.UI.Reactor.Factories;

if (args.Length == 1 && args[0] == "--self-test")
{
    TrayConsoleHelper.AttachParentConsoleIfInteractive();
    return TraySelfTest.Run();
}

if (args.Length == 1 && (args[0] == "--help" || args[0] == "-h"))
{
    TrayConsoleHelper.AttachParentConsoleIfInteractive();
    Console.WriteLine(TrayLaunchOptions.Usage());
    return 0;
}

TrayLaunchOptions options;
try
{
    options = TrayLaunchOptions.Parse(args);
}
catch (Exception ex)
{
    TrayConsoleHelper.AttachParentConsoleIfInteractive();
    Console.Error.WriteLine("BOT_RUNTIME_TRAY_INVALID_ARGS: " + ex.Message);
    Console.Error.WriteLine(TrayLaunchOptions.Usage());
    return 2;
}

using var instanceMutex = TraySingleInstance.TryAcquire(options, out var acquired);
if (!acquired)
{
    return 0;
}

using var supervisor = new BotRuntimeSupervisor(options);

AppDomain.CurrentDomain.ProcessExit += (_, _) =>
{
    try { supervisor.StopSync(TimeSpan.FromSeconds(3)); } catch { }
};

ReactorApp.ShutdownPolicy = ShutdownPolicy.OnLastSurfaceClosed;
ReactorApp.Run(_ =>
{
    var controller = new TrayUiController(supervisor, options);
    controller.Initialize();
});

return 0;

internal enum SupervisorState
{
    Stopped,
    Starting,
    Running,
    Stopping,
    RestartScheduled,
    Error
}

internal sealed record SupervisorSnapshot(
    SupervisorState State,
    int? ProcessId,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? LastExitAtUtc,
    int? LastExitCode,
    int AutoRestartAttempt,
    int MaxAutoRestarts,
    string? StatusNote,
    IReadOnlyList<string> RecentLines);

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

internal static class TrayAssets
{
    public const int MaxTooltipLength = 127;

    public static string TruncateTooltip(string text, string fallback = "BotRuntime Tray")
    {
        if (string.IsNullOrEmpty(text))
        {
            return fallback.Length <= MaxTooltipLength ? fallback : fallback[..(MaxTooltipLength - 3)] + "...";
        }
        return text.Length <= MaxTooltipLength ? text : text[..(MaxTooltipLength - 3)] + "...";
    }

    public static string FormatTooltip(string title, SupervisorSnapshot snapshot)
    {
        var label = snapshot.State switch
        {
            SupervisorState.Running => $"Running (PID {snapshot.ProcessId})",
            SupervisorState.Starting => "Starting...",
            SupervisorState.Stopping => "Stopping...",
            SupervisorState.RestartScheduled => $"Restarting ({snapshot.AutoRestartAttempt}/{snapshot.MaxAutoRestarts})",
            SupervisorState.Error => snapshot.LastExitCode is int code ? $"Error (exit {code})" : "Error",
            _ => "Stopped"
        };
        var suffix = string.IsNullOrWhiteSpace(snapshot.StatusNote) ? string.Empty : $" - {snapshot.StatusNote}";
        return TruncateTooltip($"{title}: {label}{suffix}", title);
    }

    public static WindowIcon CreateStatusIcon(SupervisorState state)
    {
        var (r, g, b) = state switch
        {
            SupervisorState.Running => ((byte)0x2E, (byte)0xCC, (byte)0x71),
            SupervisorState.Starting or SupervisorState.RestartScheduled => ((byte)0xF3, (byte)0x9C, (byte)0x12),
            SupervisorState.Error => ((byte)0xE7, (byte)0x4C, (byte)0x3C),
            _ => ((byte)0x7F, (byte)0x8C, (byte)0x8D)
        };
        return WindowIcon.FromRgba(BuildCircleRgba(16, r, g, b), 16, 16);
    }

    public static byte[] BuildCircleRgba(int size, byte r, byte g, byte b)
    {
        var pixels = new byte[size * size * 4];
        var center = (size - 1) / 2.0;
        var outerRadius = size * 0.44;
        var innerRadius = size * 0.34;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                var dx = x - center;
                var dy = y - center;
                var dist = Math.Sqrt(dx * dx + dy * dy);
                int offset = (y * size + x) * 4;

                if (dist <= innerRadius)
                {
                    pixels[offset] = r;
                    pixels[offset + 1] = g;
                    pixels[offset + 2] = b;
                    pixels[offset + 3] = 0xFF;
                }
                else if (dist <= outerRadius)
                {
                    // Dark border ring improves contrast on both light and dark taskbars.
                    pixels[offset] = 0x1F;
                    pixels[offset + 1] = 0x24;
                    pixels[offset + 2] = 0x28;
                    pixels[offset + 3] = 0xFF;
                }
            }
        }
        return pixels;
    }
}

internal sealed class BotRuntimeSupervisor : IDisposable
{
    private const int MaxBufferedLines = 40;
    private const int MaxLineLength = 240;
    private const long DefaultMaxLogBytes = 1024 * 1024;

    private sealed class ChildSession
    {
        private int _disposed;

        public ChildSession(Process process)
        {
            Process = process;
        }

        public Process Process { get; }
        public TaskCompletionSource StdoutEof { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StderrEof { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ExitHandled { get; set; }

        public void DisposeProcessOnce()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try { Process.Dispose(); } catch { }
            }
        }
    }

    private readonly TrayLaunchOptions _options;
    private readonly object _gate = new();
    private readonly Queue<string> _lines = new();
    private readonly string _wrapperLogPath;

    private ChildSession? _activeSession;
    private CancellationTokenSource? _restartCts;
    private bool _disposed;
    private bool _manualStopRequested;
    private SupervisorState _state = SupervisorState.Stopped;
    private int? _processId;
    private DateTimeOffset? _startedAtUtc;
    private DateTimeOffset? _lastExitAtUtc;
    private int? _lastExitCode;
    private int _autoRestartAttempt;
    private string? _statusNote;

    // Test hooks for simulating stop timeout and log rotation without leaving orphan processes.
    internal Func<Process, TimeSpan, bool>? WaitForExitOverride { get; set; }
    internal long MaxLogBytes { get; init; } = DefaultMaxLogBytes;

    public event Action? StateChanged;

    public BotRuntimeSupervisor(TrayLaunchOptions options)
    {
        _options = options;
        _wrapperLogPath = Path.Combine(options.LogDirectory, "tray-wrapper.log");
    }

    public SupervisorSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                return new SupervisorSnapshot(
                    _state,
                    _processId,
                    _startedAtUtc,
                    _lastExitAtUtc,
                    _lastExitCode,
                    _autoRestartAttempt,
                    _options.MaxAutoRestarts,
                    _statusNote,
                    _lines.ToArray());
            }
        }
    }

    public void Start() => StartInternal(expectedRestartCts: null);

    internal void StartFromScheduledRestartForTest(CancellationTokenSource cts) => StartInternal(cts);

    private void StartInternal(CancellationTokenSource? expectedRestartCts)
    {
        lock (_gate)
        {
            if (_disposed || _state == SupervisorState.Stopping)
            {
                return;
            }
            if (_activeSession is not null)
            {
                bool stillAlive = true;
                try { stillAlive = !_activeSession.Process.HasExited; } catch { }
                if (stillAlive || !_activeSession.ExitHandled)
                {
                    return;
                }
            }
            if (expectedRestartCts is not null)
            {
                if (_manualStopRequested || !ReferenceEquals(_restartCts, expectedRestartCts))
                {
                    return;
                }
                CancelPendingRestartLocked();
            }
            else
            {
                CancelPendingRestartLocked();
                _manualStopRequested = false;
            }

            if (!File.Exists(_options.ExePath))
            {
                _state = SupervisorState.Error;
                _processId = null;
                _statusNote = $"Executable not found: {_options.ExePath}";
                AppendLineLocked($"[wrapper] {_statusNote}");
                NotifyChanged();
                return;
            }

            _state = SupervisorState.Starting;
            _statusNote = null;

            var startInfo = new ProcessStartInfo(_options.ExePath)
            {
                WorkingDirectory = _options.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var arg in _options.ChildArguments)
            {
                startInfo.ArgumentList.Add(arg);
            }

            Process? newProcess = null;
            ChildSession? session = null;
            try
            {
                newProcess = new Process { StartInfo = startInfo, EnableRaisingEvents = false };
                session = new ChildSession(newProcess);
                var capturedSession = session;

                newProcess.OutputDataReceived += (_, e) => OnChildOutput(capturedSession, "out", e.Data, capturedSession.StdoutEof);
                newProcess.ErrorDataReceived += (_, e) => OnChildOutput(capturedSession, "err", e.Data, capturedSession.StderrEof);
                newProcess.Exited += (_, _) => _ = Task.Run(() => HandleProcessExitedAsync(capturedSession));

                if (!newProcess.Start())
                {
                    throw new InvalidOperationException("Process.Start returned false.");
                }

                // Establish ownership before enabling events and reading streams so an immediate exit cannot race past Start.
                _activeSession = session;
                _processId = newProcess.Id;
                _startedAtUtc = DateTimeOffset.UtcNow;
                _state = SupervisorState.Running;
                AppendLineLocked($"[wrapper] started PID {_processId}: {Path.GetFileName(_options.ExePath)}");

                newProcess.BeginOutputReadLine();
                newProcess.BeginErrorReadLine();
                newProcess.EnableRaisingEvents = true;
            }
            catch (Exception ex)
            {
                if (session is not null && ReferenceEquals(_activeSession, session))
                {
                    _activeSession = null;
                }
                if (session is not null)
                {
                    session.DisposeProcessOnce();
                }
                else
                {
                    newProcess?.Dispose();
                }
                _processId = null;
                _state = SupervisorState.Error;
                _statusNote = ex.Message;
                AppendLineLocked($"[wrapper] start failed: {ex.Message}");
            }
        }

        NotifyChanged();
    }

    public Task StopAsync() => Task.Run(() => StopSync(TimeSpan.FromSeconds(5)));

    public async Task RestartAsync()
    {
        await StopAsync().ConfigureAwait(false);
        lock (_gate)
        {
            if (_activeSession is not null)
            {
                return;
            }
            _autoRestartAttempt = 0;
        }
        Start();
    }

    public void StopSync(TimeSpan timeout)
    {
        ChildSession? target;
        lock (_gate)
        {
            _manualStopRequested = true;
            CancelPendingRestartLocked();
            target = _activeSession;
            if (target is null)
            {
                _processId = null;
                if (_state != SupervisorState.Error)
                {
                    _state = SupervisorState.Stopped;
                }
                NotifyChanged();
                return;
            }
            _state = SupervisorState.Stopping;
            _statusNote = "Stopping child process...";
        }

        NotifyChanged();

        bool exited = false;
        try
        {
            if (WaitForExitOverride is not null)
            {
                exited = WaitForExitOverride(target.Process, timeout);
            }
            else
            {
                if (!target.Process.HasExited)
                {
                    target.Process.Kill(entireProcessTree: true);
                }
                exited = target.Process.WaitForExit((int)timeout.TotalMilliseconds);
            }

            if (exited)
            {
                // Drain async stdout/stderr callbacks before clearing _activeSession and disposing.
                Task.WhenAny(Task.WhenAll(target.StdoutEof.Task, target.StderrEof.Task), Task.Delay(500)).GetAwaiter().GetResult();
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                AppendLineLocked($"[wrapper] stop warning: {ex.Message}");
            }
            try { exited = target.Process.HasExited; } catch { exited = false; }
        }

        bool disposeTarget = false;
        lock (_gate)
        {
            if (!exited)
            {
                if (ReferenceEquals(_activeSession, target))
                {
                    _state = SupervisorState.Error;
                    _statusNote = "Stop timed out; child process may still be running.";
                    AppendLineLocked($"[wrapper] {_statusNote}");
                }
            }
            else if (ReferenceEquals(_activeSession, target) && !target.ExitHandled)
            {
                target.ExitHandled = true;
                int? code = null;
                try { code = target.Process.ExitCode; } catch { }
                _activeSession = null;
                _processId = null;
                _lastExitAtUtc = DateTimeOffset.UtcNow;
                _lastExitCode = code;
                _state = SupervisorState.Stopped;
                _statusNote = "Stopped by user.";
                disposeTarget = true;
            }
        }

        if (disposeTarget)
        {
            target.DisposeProcessOnce();
        }
        NotifyChanged();
    }

    private void OnChildOutput(ChildSession session, string stream, string? line, TaskCompletionSource eof)
    {
        if (line is null)
        {
            eof.TrySetResult();
            return;
        }
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_activeSession, session))
            {
                return;
            }
            AppendLineLocked($"[{stream}] {line}");
        }
        NotifyChanged();
    }

    private async Task HandleProcessExitedAsync(ChildSession session)
    {
        // Keep _activeSession intact until redirected streams finish flushing final error/output lines.
        await Task.WhenAny(Task.WhenAll(session.StdoutEof.Task, session.StderrEof.Task), Task.Delay(1000)).ConfigureAwait(false);

        int exitCode = -1;
        try { exitCode = session.Process.ExitCode; } catch { }
        var exitedAt = DateTimeOffset.UtcNow;

        TimeSpan? retryDelay = null;
        CancellationTokenSource? retryCts = null;
        bool shouldDispose = false;

        lock (_gate)
        {
            if (!ReferenceEquals(_activeSession, session) || session.ExitHandled)
            {
                return;
            }

            session.ExitHandled = true;
            _activeSession = null;
            _processId = null;
            _lastExitAtUtc = exitedAt;
            _lastExitCode = exitCode;
            AppendLineLocked($"[wrapper] exited with code {exitCode}");
            shouldDispose = true;

            if (_disposed || _manualStopRequested)
            {
                _state = SupervisorState.Stopped;
                _statusNote = "Stopped.";
            }
            else
            {
                if (TrayRestartPolicy.ShouldResetAttempts(_startedAtUtc, exitedAt))
                {
                    _autoRestartAttempt = 0;
                }

                retryDelay = TrayRestartPolicy.GetNextDelay(_autoRestartAttempt, _options.MaxAutoRestarts);
                if (retryDelay is not null)
                {
                    _autoRestartAttempt++;
                    _state = SupervisorState.RestartScheduled;
                    _statusNote = $"Exited ({exitCode}). Restarting in {retryDelay.Value.TotalSeconds:0}s ({_autoRestartAttempt}/{_options.MaxAutoRestarts})";
                    CancelPendingRestartLocked();
                    _restartCts = new CancellationTokenSource();
                    retryCts = _restartCts;
                }
                else
                {
                    _state = SupervisorState.Error;
                    _statusNote = $"Exited with code {exitCode}. Auto-restart limit reached.";
                }
            }
        }

        if (shouldDispose)
        {
            session.DisposeProcessOnce();
        }
        NotifyChanged();

        if (retryDelay is not null && retryCts is not null)
        {
            _ = ScheduleRestartAsync(retryDelay.Value, retryCts);
        }
    }

    private async Task ScheduleRestartAsync(TimeSpan delay, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(delay, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        StartInternal(cts);
    }

    private void CancelPendingRestartLocked()
    {
        if (_restartCts is not null)
        {
            try { _restartCts.Cancel(); } catch { }
            _restartCts.Dispose();
            _restartCts = null;
        }
    }

    private void AppendLineLocked(string text)
    {
        var sanitized = text.Length <= MaxLineLength ? text : text[..(MaxLineLength - 3)] + "...";
        var stamped = $"{DateTimeOffset.Now:HH:mm:ss} {sanitized}";
        _lines.Enqueue(stamped);
        while (_lines.Count > MaxBufferedLines)
        {
            _lines.Dequeue();
        }
        TryWriteLogFile(stamped);
    }

    private void TryWriteLogFile(string line)
    {
        try
        {
            var dir = Path.GetDirectoryName(_wrapperLogPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            if (MaxLogBytes > 0 && File.Exists(_wrapperLogPath))
            {
                var info = new FileInfo(_wrapperLogPath);
                if (info.Length >= MaxLogBytes)
                {
                    File.Move(_wrapperLogPath, _wrapperLogPath + ".1", overwrite: true);
                }
            }
            File.AppendAllText(_wrapperLogPath, line + Environment.NewLine, Encoding.UTF8);
        }
        catch
        {
            // Logging failure must not terminate the supervisor.
        }
    }

    private void NotifyChanged() => StateChanged?.Invoke();

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            CancelPendingRestartLocked();
        }
        StopSync(TimeSpan.FromSeconds(3));
    }
}

internal sealed class TrayUiController
{
    private static readonly WindowKey TrayKey = WindowKey.Of("bot-runtime-tray");
    private static readonly WindowKey StatusWindowKey = WindowKey.Of("bot-runtime-status");

    private readonly BotRuntimeSupervisor _supervisor;
    private readonly TrayLaunchOptions _options;
    private ReactorTrayIcon? _tray;
    private SupervisorState? _lastIconState;

    public TrayUiController(BotRuntimeSupervisor supervisor, TrayLaunchOptions options)
    {
        _supervisor = supervisor;
        _options = options;
    }

    public void Initialize()
    {
        var snapshot = _supervisor.Snapshot;
        _lastIconState = snapshot.State;
        _tray = ReactorApp.OpenTrayIcon(new TrayIconSpec(
            Icon: TrayAssets.CreateStatusIcon(snapshot.State),
            Tooltip: TrayAssets.FormatTooltip(_options.Title, snapshot),
            Key: TrayKey));

        _tray.Click += (_, _) => OpenFlyout();
        _tray.RightClick += (_, _) => OpenFlyout();

        _supervisor.StateChanged += () =>
        {
            ReactorApp.UIDispatcher?.TryEnqueue(SyncTrayShell);
        };

        if (_options.AutoStart)
        {
            _supervisor.Start();
        }
    }

    private void SyncTrayShell()
    {
        if (_tray is null)
        {
            return;
        }
        var snapshot = _supervisor.Snapshot;
        var nextTooltip = TrayAssets.FormatTooltip(_options.Title, snapshot);
        if (_lastIconState != snapshot.State)
        {
            _lastIconState = snapshot.State;
            _tray.Update(new TrayIconSpec(
                Icon: TrayAssets.CreateStatusIcon(snapshot.State),
                Tooltip: nextTooltip,
                Key: TrayKey));
        }
        else if (!string.Equals(_tray.Tooltip, nextTooltip, StringComparison.Ordinal))
        {
            _tray.Tooltip = nextTooltip;
        }
    }

    private void OpenFlyout()
    {
        if (_tray is null)
        {
            return;
        }
        _tray.ShowFlyout(Component<TrayFlyoutView, TrayViewContext>(new TrayViewContext(_supervisor, _options, _tray, OpenStatusWindow, ExitApplication)));
    }

    private void OpenStatusWindow()
    {
        var existing = ReactorApp.FindWindow(StatusWindowKey);
        if (existing is not null)
        {
            existing.Show();
            existing.Activate();
            return;
        }

        ReactorApp.OpenWindow(
            new WindowSpec
            {
                Key = StatusWindowKey,
                Title = _options.Title,
                Width = 720,
                Height = 520,
                Icon = TrayAssets.CreateStatusIcon(_supervisor.Snapshot.State)
            },
            _ => Component<StatusWindowView, TrayViewContext>(new TrayViewContext(_supervisor, _options, _tray, OpenStatusWindow, ExitApplication)));
    }

    private void ExitApplication()
    {
        _tray?.HideFlyout();
        _supervisor.Dispose();
        _tray?.Close();
        ReactorApp.Exit();
    }
}

internal sealed record TrayViewContext(
    BotRuntimeSupervisor Supervisor,
    TrayLaunchOptions Options,
    ReactorTrayIcon? Tray,
    Action OpenStatusWindow,
    Action ExitApplication);

internal static class TrayViewFormatting
{
    public static bool IsStopping(SupervisorSnapshot snapshot)
        => snapshot.State == SupervisorState.Stopping;

    public static bool IsChildActive(SupervisorSnapshot snapshot)
        => snapshot.State is SupervisorState.Running or SupervisorState.Starting or SupervisorState.Stopping
           || snapshot.ProcessId is not null;

    public static string PrimaryActionLabel(SupervisorSnapshot snapshot)
        => IsStopping(snapshot) ? "Stopping..." : (IsChildActive(snapshot) ? "Stop" : "Start");

    public static void ToggleStartStop(BotRuntimeSupervisor supervisor, SupervisorSnapshot snapshot)
    {
        if (IsStopping(snapshot))
        {
            return;
        }
        if (IsChildActive(snapshot))
        {
            _ = supervisor.StopAsync();
        }
        else
        {
            supervisor.Start();
        }
    }

    public static string StateLabel(SupervisorSnapshot snapshot) => snapshot.State switch
    {
        SupervisorState.Running => $"Running (PID {snapshot.ProcessId})",
        SupervisorState.Starting => "Starting...",
        SupervisorState.Stopping => "Stopping...",
        SupervisorState.RestartScheduled => $"Restarting ({snapshot.AutoRestartAttempt}/{snapshot.MaxAutoRestarts})",
        SupervisorState.Error => snapshot.LastExitCode is int code ? $"Error (exit {code})" : "Error",
        _ => "Stopped"
    };

    public static Action Subscribe(BotRuntimeSupervisor supervisor, Action<SupervisorSnapshot> onSnapshot)
    {
        void OnChanged() => ReactorApp.UIDispatcher?.TryEnqueue(() => onSnapshot(supervisor.Snapshot));
        supervisor.StateChanged += OnChanged;
        onSnapshot(supervisor.Snapshot);
        return () => supervisor.StateChanged -= OnChanged;
    }

    public static ProcessStartInfo? BuildExplorerStartInfo(string path)
    {
        var target = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(target) || !Directory.Exists(target))
        {
            return null;
        }
        var startInfo = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
        startInfo.ArgumentList.Add(target);
        return startInfo;
    }

    public static void OpenDirectoryInExplorer(string path)
    {
        try
        {
            var startInfo = BuildExplorerStartInfo(path);
            if (startInfo is not null)
            {
                Process.Start(startInfo);
            }
        }
        catch
        {
            // Ignore shell open failure from UI button.
        }
    }
}

internal sealed class TrayFlyoutView : Component<TrayViewContext>
{
    public override Element Render()
    {
        var (snapshot, setSnapshot) = UseState(Props.Supervisor.Snapshot);

        UseEffect(() => TrayViewFormatting.Subscribe(Props.Supervisor, setSnapshot), Props.Supervisor);

        bool isBusy = TrayViewFormatting.IsStopping(snapshot);
        var recentTail = snapshot.RecentLines.Count > 0
            ? string.Join('\n', snapshot.RecentLines.TakeLast(3))
            : "No stdout/stderr output yet (idle)";

        return VStack(8,
            TextBlock(Props.Options.Title).FontSize(16),
            TextBlock(TrayViewFormatting.StateLabel(snapshot)).FontSize(13),
            TextBlock(string.IsNullOrWhiteSpace(snapshot.StatusNote)
                ? (Props.Options.DataRoot ?? Props.Options.WorkingDirectory)
                : snapshot.StatusNote!).FontSize(11).TextWrapping(TextWrapping.Wrap),
            Border(
                TextBlock(recentTail).FontSize(11).TextWrapping(TextWrapping.Wrap)
            ).Padding(8),
            Button(TrayViewFormatting.PrimaryActionLabel(snapshot), () => TrayViewFormatting.ToggleStartStop(Props.Supervisor, snapshot))
                .HorizontalAlignment(HorizontalAlignment.Stretch),
            Button("Restart", () =>
            {
                if (!isBusy) _ = Props.Supervisor.RestartAsync();
            }).HorizontalAlignment(HorizontalAlignment.Stretch),
            HStack(6,
                Button("Status Window", () =>
                {
                    Props.Tray?.HideFlyout();
                    Props.OpenStatusWindow();
                }),
                Button("Open Logs", () =>
                {
                    Props.Tray?.HideFlyout();
                    TrayViewFormatting.OpenDirectoryInExplorer(Props.Options.LogDirectory);
                })
            ),
            Button("Exit Tray", () => Props.ExitApplication())
                .HorizontalAlignment(HorizontalAlignment.Stretch)
        ).Padding(12);
    }
}

internal sealed class StatusWindowView : Component<TrayViewContext>
{
    public override Element Render()
    {
        var window = UseWindow();
        var (snapshot, setSnapshot) = UseState(Props.Supervisor.Snapshot);

        UseEffect(() =>
        {
            if (window is null) return () => { };
            void OnClosing(object? _, WindowClosingEventArgs e)
            {
                if (e.Reason != WindowCloseReason.UserClosed) return;
                e.Cancel = true;
                window.Hide();
            }
            window.Closing += OnClosing;
            return () => window.Closing -= OnClosing;
        }, window ?? (object)"no-window");

        UseEffect(() => TrayViewFormatting.Subscribe(Props.Supervisor, setSnapshot), Props.Supervisor);

        bool isBusy = TrayViewFormatting.IsStopping(snapshot);
        var logText = snapshot.RecentLines.Count > 0
            ? string.Join('\n', snapshot.RecentLines)
            : "(No output captured by wrapper yet)";

        return VStack(12,
            TextBlock(Props.Options.Title).FontSize(20),
            TextBlock($"State: {TrayViewFormatting.StateLabel(snapshot)}"),
            TextBlock($"Detail: {snapshot.StatusNote ?? "-"}").TextWrapping(TextWrapping.Wrap),
            TextBlock($"Executable: {Props.Options.ExePath}").TextWrapping(TextWrapping.Wrap),
            TextBlock($"Working Directory: {Props.Options.WorkingDirectory}").TextWrapping(TextWrapping.Wrap),
            TextBlock($"Arguments: {string.Join(' ', Props.Options.ChildArguments)}").TextWrapping(TextWrapping.Wrap),
            HStack(8,
                Button(TrayViewFormatting.PrimaryActionLabel(snapshot), () => TrayViewFormatting.ToggleStartStop(Props.Supervisor, snapshot)),
                Button("Restart", () =>
                {
                    if (!isBusy) _ = Props.Supervisor.RestartAsync();
                }),
                Button("Open Logs", () => TrayViewFormatting.OpenDirectoryInExplorer(Props.Options.LogDirectory)),
                Button("Hide to Tray", () => window?.Hide()),
                Button("Exit Tray", () => Props.ExitApplication())
            ),
            ScrollViewer(
                TextBlock(logText).FontSize(12).TextWrapping(TextWrapping.Wrap)
            ).Padding(8)
        ).Padding(16);
    }
}

internal static class TrayConsoleHelper
{
    private const uint AttachParentProcess = 0xFFFFFFFF;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    public static void AttachParentConsoleIfInteractive()
    {
        if (!Console.IsOutputRedirected)
        {
            AttachConsole(AttachParentProcess);
        }
    }
}

internal static class TraySelfTest
{
    public static int Run()
    {
        try
        {
            TestRequiresChildArguments();
            TestRelativeDataRootResolvesAgainstWorkingDir();
            TestRepoDiscoveryAndExeResolution();
            TestCustomPassthroughOptions();
            TestTooltipLimit();
            TestIconGeneration();
            TestRestartBackoffAndReset();
            TestMutexKeyStability();
            TestSupervisorMissingExecutable();
            TestSupervisorRealChildLifecycleAndLogDir();
            TestSupervisorLogRotation();
            TestSupervisorStopTimeoutAndManualStopRace();
            TestExplorerArgumentListWithSpaces();
            Console.WriteLine("TRAY_WRAPPER_SELF_TEST_OK");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("TRAY_WRAPPER_SELF_TEST_FAILED: " + ex);
            return 1;
        }
    }

    private static void TestRequiresChildArguments()
    {
        foreach (var badArgs in new string[][]
        {
            ["--no-auto-start"],
            ["dot-exchange", "--mode", "watch"],
            ["--unknown-flag", "--", "dot-exchange"]
        })
        {
            bool threw = false;
            try
            {
                TrayLaunchOptions.Parse(badArgs);
            }
            catch (ArgumentException)
            {
                threw = true;
            }
            Assert(threw, "invalid args without proper '--' separator throw ArgumentException");
        }
    }

    private static void TestRelativeDataRootResolvesAgainstWorkingDir()
    {
        var temp = Directory.CreateTempSubdirectory("tray-rel-data-");
        try
        {
            var workDir = Path.Combine(temp.FullName, "repo-work");
            var otherDir = Path.Combine(temp.FullName, "caller-cwd");
            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(otherDir);

            var parsed = TrayLaunchOptions.Parse(
                ["--working-dir", workDir, "--", "dot-exchange", "--data-root", "rel-data"],
                baseDirOverride: otherDir,
                currentDirOverride: otherDir);
            var expectedDataRoot = Path.GetFullPath("rel-data", workDir);
            Assert(string.Equals(parsed.DataRoot, expectedDataRoot, StringComparison.OrdinalIgnoreCase), "relative --data-root resolves against workingDir");
            Assert(string.Equals(parsed.LogDirectory, expectedDataRoot, StringComparison.OrdinalIgnoreCase), "default log dir uses workingDir-relative dataRoot");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void TestRepoDiscoveryAndExeResolution()
    {
        var temp = Directory.CreateTempSubdirectory("tray-opt-");
        try
        {
            var botsDir = Directory.CreateDirectory(Path.Combine(temp.FullName, "bots"));
            File.WriteAllText(Path.Combine(botsDir.FullName, "catalog.json"), "{}");
            var runtimeBin = Directory.CreateDirectory(Path.Combine(temp.FullName, "scripts", "bin", "dot-runtime"));
            var expectedExe = Path.Combine(runtimeBin.FullName, "Run-BotRuntime.exe");
            File.WriteAllBytes(expectedExe, []);
            var nested = Directory.CreateDirectory(Path.Combine(temp.FullName, "harness", "scripts"));

            var parsed = TrayLaunchOptions.Parse(
                ["--", "dot-exchange", "--mode", "watch"],
                baseDirOverride: nested.FullName,
                currentDirOverride: nested.FullName);
            Assert(string.Equals(parsed.WorkingDirectory, temp.FullName, StringComparison.OrdinalIgnoreCase), "repo root working dir");
            Assert(string.Equals(parsed.ExePath, expectedExe, StringComparison.OrdinalIgnoreCase), "resolved Run-BotRuntime.exe");
            Assert(parsed.Title == "BotRuntime Tray", "default title");
            Assert(parsed.AutoStart, "auto start default");
            Assert(parsed.MaxAutoRestarts == 3, "max auto restarts default");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void TestCustomPassthroughOptions()
    {
        var parsed = TrayLaunchOptions.Parse([
            "--title", "Custom Tray",
            "--exe", @"C:\tools\Run-BotRuntime.exe",
            "--working-dir", @"C:\repo",
            "--no-auto-start",
            "--max-auto-restarts", "5",
            "--",
            "dot-exchange", "--data-root", @"C:\data\custom", "--mode", "once"
        ]);
        Assert(parsed.Title == "Custom Tray", "title override");
        Assert(parsed.ExePath.EndsWith("Run-BotRuntime.exe", StringComparison.OrdinalIgnoreCase), "exe override");
        Assert(!parsed.AutoStart, "no-auto-start flag");
        Assert(parsed.MaxAutoRestarts == 5, "max-auto-restarts override");
        Assert(parsed.ChildArguments.SequenceEqual((string[])["dot-exchange", "--data-root", @"C:\data\custom", "--mode", "once"]), "passthrough child args");
        Assert(string.Equals(parsed.DataRoot, Path.GetFullPath(@"C:\data\custom"), StringComparison.OrdinalIgnoreCase), "data root extracted");
    }

    private static void TestTooltipLimit()
    {
        var longNote = new string('x', 200);
        var snapshot = new SupervisorSnapshot(SupervisorState.Error, null, null, null, 1, 0, 3, longNote, []);
        var tip = TrayAssets.FormatTooltip("BotRuntime Tray", snapshot);
        Assert(tip.Length <= TrayAssets.MaxTooltipLength, "tooltip length <= 127");
        Assert(tip.EndsWith("...", StringComparison.Ordinal), "tooltip truncated with ellipsis");
    }

    private static void TestIconGeneration()
    {
        var rgba = TrayAssets.BuildCircleRgba(16, 0x2E, 0xCC, 0x71);
        Assert(rgba.Length == 16 * 16 * 4, "16x16 rgba byte length");
        int centerOffset = (8 * 16 + 8) * 4;
        Assert(rgba[centerOffset] == 0x2E && rgba[centerOffset + 1] == 0xCC && rgba[centerOffset + 3] == 0xFF, "center pixel colored");
        Assert(rgba[3] == 0x00, "corner pixel transparent");
    }

    private static void TestRestartBackoffAndReset()
    {
        var t0 = DateTimeOffset.UtcNow;
        Assert(!TrayRestartPolicy.ShouldResetAttempts(t0, t0.AddSeconds(10)), "short run does not reset attempts");
        Assert(TrayRestartPolicy.ShouldResetAttempts(t0, t0.AddSeconds(61)), "long run resets attempts");
        Assert(TrayRestartPolicy.GetNextDelay(0, 3) == TimeSpan.FromSeconds(2), "attempt 0 delay 2s");
        Assert(TrayRestartPolicy.GetNextDelay(2, 3) == TimeSpan.FromSeconds(15), "attempt 2 delay 15s");
        Assert(TrayRestartPolicy.GetNextDelay(3, 3) is null, "limit reached returns null");
    }

    private static void TestMutexKeyStability()
    {
        var a = TrayLaunchOptions.Parse(["--exe", @"C:\a\Run-BotRuntime.exe", "--working-dir", @"C:\a", "--", "dot-exchange"]);
        var b = TrayLaunchOptions.Parse(["--exe", @"c:\A\Run-BotRuntime.exe", "--working-dir", @"c:\A", "--", "dot-exchange"]);
        var c = TrayLaunchOptions.Parse(["--exe", @"C:\a\Run-BotRuntime.exe", "--working-dir", @"C:\a", "--", "other"]);
        Assert(TraySingleInstance.ComputeInstanceMutexName(a) == TraySingleInstance.ComputeInstanceMutexName(b), "case-insensitive path mutex match");
        Assert(TraySingleInstance.ComputeInstanceMutexName(a) != TraySingleInstance.ComputeInstanceMutexName(c), "different args get distinct mutex");
    }

    private static void TestSupervisorMissingExecutable()
    {
        var temp = Directory.CreateTempSubdirectory("tray-sup-missing-");
        try
        {
            var opts = TrayLaunchOptions.Parse([
                "--exe", Path.Combine(temp.FullName, "nonexistent.exe"),
                "--working-dir", temp.FullName,
                "--max-auto-restarts", "0",
                "--", "--version"
            ]);
            using var supervisor = new BotRuntimeSupervisor(opts);
            supervisor.Start();
            var snap = supervisor.Snapshot;
            Assert(snap.State == SupervisorState.Error, "missing exe yields Error state");
            Assert(snap.StatusNote?.Contains("Executable not found", StringComparison.Ordinal) == true, "missing exe note recorded");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void TestSupervisorRealChildLifecycleAndLogDir()
    {
        var dataTemp = Directory.CreateTempSubdirectory("tray-sup-data-");
        var logTemp = Directory.CreateTempSubdirectory("tray-sup-log-");
        try
        {
            var cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            if (!File.Exists(cmdExe))
            {
                return;
            }
            var opts = TrayLaunchOptions.Parse([
                "--exe", cmdExe,
                "--working-dir", dataTemp.FullName,
                "--log-dir", logTemp.FullName,
                "--max-auto-restarts", "0",
                "--",
                "/c", "echo tray_out_line && echo tray_err_line 1>&2 && exit /b 7"
            ]);
            opts = opts with { DataRoot = dataTemp.FullName };

            using var exited = new ManualResetEventSlim(false);
            using var supervisor = new BotRuntimeSupervisor(opts);
            supervisor.StateChanged += () =>
            {
                var s = supervisor.Snapshot;
                if (s.State == SupervisorState.Error && s.LastExitCode is not null)
                {
                    exited.Set();
                }
            };
            supervisor.Start();
            Assert(exited.Wait(TimeSpan.FromSeconds(15)), "short-lived child exited cleanly");
            var snap = supervisor.Snapshot;
            Assert(snap.LastExitCode == 7, "cmd exited with code 7");
            Assert(snap.RecentLines.Any(l => l.Contains("[out] tray_out_line", StringComparison.Ordinal)), "stdout drained before dispose");
            Assert(snap.RecentLines.Any(l => l.Contains("[err] tray_err_line", StringComparison.Ordinal)), "stderr drained before dispose");
            Assert(File.Exists(Path.Combine(logTemp.FullName, "tray-wrapper.log")), "wrapper log written to configured --log-dir");
            Assert(!File.Exists(Path.Combine(dataTemp.FullName, "tray-wrapper.log")), "wrapper log not written to DataRoot when --log-dir is set");
        }
        finally
        {
            dataTemp.Delete(recursive: true);
            logTemp.Delete(recursive: true);
        }
    }

    private static void TestSupervisorLogRotation()
    {
        var temp = Directory.CreateTempSubdirectory("tray-sup-rotate-");
        try
        {
            var missingExe = Path.Combine(temp.FullName, "missing.exe");
            var opts = TrayLaunchOptions.Parse([
                "--exe", missingExe,
                "--working-dir", temp.FullName,
                "--log-dir", temp.FullName,
                "--", "--version"
            ]);
            using var supervisor = new BotRuntimeSupervisor(opts) { MaxLogBytes = 200 };
            for (int i = 0; i < 6; i++)
            {
                supervisor.Start();
            }
            var mainLog = Path.Combine(temp.FullName, "tray-wrapper.log");
            var rotatedLog = Path.Combine(temp.FullName, "tray-wrapper.log.1");
            Assert(File.Exists(mainLog), "active log file exists");
            Assert(File.Exists(rotatedLog), "rotated backup log file exists");
            Assert(new FileInfo(mainLog).Length < 400, "active log remains bounded after rotation");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void TestSupervisorStopTimeoutAndManualStopRace()
    {
        var temp = Directory.CreateTempSubdirectory("tray-sup-stop-");
        try
        {
            var cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            if (!File.Exists(cmdExe))
            {
                return;
            }
            var opts = TrayLaunchOptions.Parse([
                "--exe", cmdExe,
                "--working-dir", temp.FullName,
                "--log-dir", temp.FullName,
                "--max-auto-restarts", "2",
                "--",
                "/c", "ping -n 30 127.0.0.1 >nul"
            ]);
            using var supervisor = new BotRuntimeSupervisor(opts);
            supervisor.WaitForExitOverride = (_, _) => false;
            supervisor.Start();
            Assert(supervisor.Snapshot.State == SupervisorState.Running, "long child started");

            supervisor.StopSync(TimeSpan.FromMilliseconds(50));
            var timedOutSnap = supervisor.Snapshot;
            Assert(timedOutSnap.State == SupervisorState.Error, "stop timeout reports Error instead of Stopped");
            Assert(timedOutSnap.ProcessId is not null, "stop timeout retains ProcessId");
            Assert(TrayViewFormatting.IsChildActive(timedOutSnap), "UI treats timed-out tracked child as active so Stop can be retried");
            Assert(TrayViewFormatting.PrimaryActionLabel(timedOutSnap) == "Stop", "primary button stays Stop after timeout");
            Assert(timedOutSnap.StatusNote?.Contains("timed out", StringComparison.OrdinalIgnoreCase) == true, "stop timeout status note set");

            using var staleCts = new CancellationTokenSource();
            supervisor.StartFromScheduledRestartForTest(staleCts);
            Assert(supervisor.Snapshot.State == SupervisorState.Error, "stale restart cannot bypass manual stop or tracked child");

            supervisor.WaitForExitOverride = null;
            TrayViewFormatting.ToggleStartStop(supervisor, timedOutSnap);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (supervisor.Snapshot.State != SupervisorState.Stopped && DateTimeOffset.UtcNow < deadline)
            {
                Thread.Sleep(50);
            }
            Assert(supervisor.Snapshot.State == SupervisorState.Stopped, "retrying Stop transitions timed-out child to Stopped");
            Assert(TrayViewFormatting.PrimaryActionLabel(supervisor.Snapshot) == "Start", "primary button returns to Start after real stop");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void TestExplorerArgumentListWithSpaces()
    {
        var temp = Directory.CreateTempSubdirectory("tray explorer spaces ");
        try
        {
            var info = TrayViewFormatting.BuildExplorerStartInfo(temp.FullName);
            Assert(info is not null, "BuildExplorerStartInfo returns ProcessStartInfo");
            Assert(info!.UseShellExecute, "UseShellExecute enabled for explorer.exe");
            Assert(info.ArgumentList.Count == 1 && info.ArgumentList[0] == temp.FullName, "path with spaces passed as single ArgumentList entry");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("Assertion failed: " + message);
        }
    }
}
