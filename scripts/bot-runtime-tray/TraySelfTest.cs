using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace BotRuntimeTray;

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
            TestFatalErrorDialogHook();
            TestDiagnosticLogEntry();
            TestNativeWindowHelperMissingHandle();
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

    private static void TestFatalErrorDialogHook()
    {
        string? capturedTitle = null;
        string? capturedMessage = null;
        try
        {
            TrayConsoleHelper.ErrorDialogOverride = (t, m) =>
            {
                capturedTitle = t;
                capturedMessage = m;
            };
            TrayConsoleHelper.NotifyFatalError("Test Title", "Test failure details");
            Assert(capturedTitle == "Test Title", "fatal error hook captures title");
            Assert(capturedMessage == "Test failure details", "fatal error hook captures message");
        }
        finally
        {
            TrayConsoleHelper.ErrorDialogOverride = null;
        }
    }

    private static void TestDiagnosticLogEntry()
    {
        var temp = Directory.CreateTempSubdirectory("tray-diag-");
        try
        {
            var opts = TrayLaunchOptions.Parse([
                "--exe", Path.Combine(temp.FullName, "Run-BotRuntime.exe"),
                "--working-dir", temp.FullName,
                "--log-dir", temp.FullName,
                "--", "--version"
            ]);
            using var supervisor = new BotRuntimeSupervisor(opts);
            supervisor.LogDiagnostic("ui", "probe-ui-event");
            var logPath = Path.Combine(temp.FullName, "tray-wrapper.log");
            Assert(File.Exists(logPath), "diagnostic log creates wrapper log");
            Assert(File.ReadAllText(logPath).Contains("[ui] probe-ui-event", StringComparison.Ordinal), "diagnostic entry persisted");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void TestNativeWindowHelperMissingHandle()
    {
        var hwnd = TrayNativeWindowHelper.FindOwnWindowByTitle(Environment.ProcessId, "NonExistentTrayWindow_" + Guid.NewGuid().ToString("N"));
        Assert(hwnd == 0, "missing window returns 0");
        Assert(!TrayNativeWindowHelper.BringToFront(0, topMost: true), "BringToFront(0) returns false safely");
        Assert(!TrayNativeWindowHelper.IsTopMost(0), "IsTopMost(0) returns false safely");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("Assertion failed: " + message);
        }
    }
}
