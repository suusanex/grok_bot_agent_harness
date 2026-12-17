using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BotRuntimeTray;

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

    public void LogDiagnostic(string category, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            AppendLineLocked($"[{category}] {message}");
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
