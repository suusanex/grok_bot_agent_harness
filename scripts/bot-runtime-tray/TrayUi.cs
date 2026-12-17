using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
