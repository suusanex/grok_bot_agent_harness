#!/usr/bin/env dotnet
#:package Microsoft.UI.Reactor@0.1.0-preview.18
#:property OutputType=WinExe
#:property TargetFramework=net10.0-windows10.0.22621.0
#:property UseWinUI=true
#:property WindowsPackageType=None
#:property RuntimeIdentifier=win-x64
#:property PublishAot=false
#:include bot-runtime-tray/TrayOptions.cs
#:include bot-runtime-tray/BotRuntimeSupervisor.cs
#:include bot-runtime-tray/TrayUi.cs
#:include bot-runtime-tray/TraySelfTest.cs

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
using BotRuntimeTray;
using Microsoft.UI.Reactor;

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
    TrayConsoleHelper.NotifyFatalError(
        "BotRuntime Tray - Invalid Arguments",
        ex.Message + Environment.NewLine + Environment.NewLine + TrayLaunchOptions.Usage(),
        prefix: "BOT_RUNTIME_TRAY_INVALID_ARGS");
    return 2;
}

BotRuntimeSupervisor? supervisor = null;
try
{
    using var instanceMutex = TraySingleInstance.TryAcquire(options, out var acquired);
    if (!acquired)
    {
        return 0;
    }

    supervisor = new BotRuntimeSupervisor(options);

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
}
catch (Exception ex)
{
    try { supervisor?.LogDiagnostic("fatal", ex.ToString()); } catch { }
    TrayConsoleHelper.NotifyFatalError(options.Title, $"Unexpected error: {ex.Message}");
    return 1;
}
finally
{
    supervisor?.Dispose();
}
