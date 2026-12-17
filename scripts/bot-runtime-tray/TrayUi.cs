using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Microsoft.UI.Reactor.Factories;

namespace BotRuntimeTray;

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

internal static class TrayNativeWindowHelper
{
    private const int GwlExStyle = -20;
    private const int WsExTopMost = 0x00000008;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpShowWindow = 0x0040;
    private static readonly nint HwndTopMost = -1;
    private static readonly nint HwndTop = 0;

    public static nint FindOwnWindowByTitle(int processId, string title)
    {
        if (string.IsNullOrEmpty(title))
        {
            return 0;
        }
        nint cursor = 0;
        while (true)
        {
            cursor = FindWindowExW(0, cursor, null, title);
            if (cursor == 0)
            {
                return 0;
            }
            GetWindowThreadProcessId(cursor, out uint pid);
            if (pid == processId)
            {
                return cursor;
            }
        }
    }

    public static bool IsTopMost(nint hwnd)
        => hwnd != 0 && (GetWindowLongW(hwnd, GwlExStyle) & WsExTopMost) != 0;

    public static bool BringToFront(nint hwnd, bool topMost)
    {
        if (hwnd == 0)
        {
            return false;
        }

        SetWindowPos(hwnd, topMost ? HwndTopMost : HwndTop, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpShowWindow);
        BringWindowToTop(hwnd);
        if (SetForegroundWindow(hwnd))
        {
            return true;
        }

        // Tray clicks come from Explorer, so Windows may block foreground activation unless thread input is attached briefly.
        nint fg = GetForegroundWindow();
        if (fg != 0 && fg != hwnd)
        {
            uint fgTid = GetWindowThreadProcessId(fg, out _);
            uint curTid = GetCurrentThreadId();
            if (fgTid != 0 && fgTid != curTid && AttachThreadInput(curTid, fgTid, true))
            {
                try
                {
                    SetWindowPos(hwnd, topMost ? HwndTopMost : HwndTop, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpShowWindow);
                    BringWindowToTop(hwnd);
                    return SetForegroundWindow(hwnd);
                }
                finally
                {
                    AttachThreadInput(curTid, fgTid, false);
                }
            }
        }
        return GetForegroundWindow() == hwnd;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowExW(nint parent, nint childAfter, string? cls, string? title);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern int GetWindowLongW(nint hWnd, int nIndex);
}

internal sealed class ReactorTraceListener : TraceListener
{
    private readonly BotRuntimeSupervisor _supervisor;

    public ReactorTraceListener(BotRuntimeSupervisor supervisor)
    {
        _supervisor = supervisor;
    }

    public override void Write(string? message)
    {
        if (!string.IsNullOrWhiteSpace(message) && message.Contains("[Reactor]", StringComparison.Ordinal))
        {
            _supervisor.LogDiagnostic("reactor", message.Trim());
        }
    }

    public override void WriteLine(string? message) => Write(message);
}

internal sealed class TrayUiController
{
    private static readonly WindowKey TrayKey = WindowKey.Of("bot-runtime-tray");
    private static readonly WindowKey StatusWindowKey = WindowKey.Of("bot-runtime-status");

    private readonly BotRuntimeSupervisor _supervisor;
    private readonly TrayLaunchOptions _options;
    private ReactorTrayIcon? _tray;
    private SupervisorState? _lastIconState;
    private ReactorTraceListener? _traceListener;

    public TrayUiController(BotRuntimeSupervisor supervisor, TrayLaunchOptions options)
    {
        _supervisor = supervisor;
        _options = options;
    }

    public void Initialize()
    {
        _traceListener = new ReactorTraceListener(_supervisor);
        Trace.Listeners.Add(_traceListener);

        var snapshot = _supervisor.Snapshot;
        _lastIconState = snapshot.State;
        _tray = ReactorApp.OpenTrayIcon(new TrayIconSpec(
            Icon: TrayAssets.CreateStatusIcon(snapshot.State),
            Tooltip: TrayAssets.FormatTooltip(_options.Title, snapshot),
            Key: TrayKey));

        _tray.Click += (_, _) => OpenFlyout("left-click");
        _tray.RightClick += (_, _) => OpenFlyout("right-click");

        _supervisor.StateChanged += () =>
        {
            ReactorApp.UIDispatcher?.TryEnqueue(SyncTrayShell);
        };

        _supervisor.LogDiagnostic("ui", $"tray icon registered id={_tray.Id}");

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

    private void OpenFlyout(string trigger)
    {
        if (_tray is null)
        {
            return;
        }
        try
        {
            _supervisor.LogDiagnostic("ui", $"open flyout ({trigger})");
            _tray.ShowFlyout(Component<TrayFlyoutView, TrayViewContext>(new TrayViewContext(_supervisor, _options, _tray, OpenStatusWindow, ExitApplication)));

            // Work around Microsoft.UI.Reactor 0.1.0-preview.18 not applying WS_EX_TOPMOST/foreground activation on tray flyouts.
            var hwnd = TrayNativeWindowHelper.FindOwnWindowByTitle(Environment.ProcessId, "ReactorTrayFlyout");
            if (hwnd != 0)
            {
                bool fg = TrayNativeWindowHelper.BringToFront(hwnd, topMost: true);
                _supervisor.LogDiagnostic("ui", $"flyout shown hwnd=0x{hwnd:X} topmost={TrayNativeWindowHelper.IsTopMost(hwnd)} fg={fg}");
            }
            else
            {
                _supervisor.LogDiagnostic("ui", "flyout hwnd not found after ShowFlyout");
            }
        }
        catch (Exception ex)
        {
            _supervisor.LogDiagnostic("ui-error", $"OpenFlyout failed: {ex}");
        }
    }

    private void OpenStatusWindow()
    {
        try
        {
            _supervisor.LogDiagnostic("ui", "open status window");
            var existing = ReactorApp.FindWindow(StatusWindowKey);
            if (existing is not null)
            {
                existing.Show();
                existing.Activate();
            }
            else
            {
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

            var hwnd = TrayNativeWindowHelper.FindOwnWindowByTitle(Environment.ProcessId, _options.Title);
            if (hwnd != 0)
            {
                TrayNativeWindowHelper.BringToFront(hwnd, topMost: false);
            }
        }
        catch (Exception ex)
        {
            _supervisor.LogDiagnostic("ui-error", $"OpenStatusWindow failed: {ex}");
        }
    }

    private void ExitApplication()
    {
        _supervisor.LogDiagnostic("ui", "exit requested");
        if (_traceListener is not null)
        {
            Trace.Listeners.Remove(_traceListener);
            _traceListener.Dispose();
            _traceListener = null;
        }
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
