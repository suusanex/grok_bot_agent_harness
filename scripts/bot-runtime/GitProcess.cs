using System.Diagnostics;
using System.Text;

namespace BotRuntime;

sealed record GitResult(int Code, string Stdout, string Stderr);

static class GitProcess
{
    public static async Task<GitResult> RunAsync(string workingDirectory, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false
        };
        // 試験用リポジトリや公開作業領域が、利用者の署名設定で止まらないようにする。
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("commit.gpgsign=false");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("user.email=bot-runtime@example.com");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("user.name=bot-runtime");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("core.autocrlf=false");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("core.eol=lf");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("safe.directory=*");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("safe.bareRepository=all");
        if (OperatingSystem.IsWindows())
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("core.longpaths=true");
        }
        start.ArgumentList.Add("--no-pager");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new RuntimeFailure("git", "git did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new GitResult(process.ExitCode, await stdout, await stderr);
    }

    public static async Task<string> RequiredAsync(string workingDirectory, params string[] args)
    {
        var result = await RunAsync(workingDirectory, args);
        if (result.Code != 0)
            throw new RuntimeFailure("git", string.Join(' ', args) + Environment.NewLine + result.Stdout + result.Stderr);
        return result.Stdout.Trim();
    }
}

static class PathSafety
{
    public static void ValidateRelative(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative)
            || Path.IsPathRooted(relative)
            || relative.StartsWith('/')
            || relative.EndsWith('/')
            || relative.Contains('\\', StringComparison.Ordinal)
            || relative.Contains(':', StringComparison.Ordinal))
            throw new RuntimeFailure("path", "Rejected relative path: " + relative);
        var segments = relative.Split('/');
        if (segments.Any(seg => string.IsNullOrEmpty(seg) || seg is "." or ".."))
            throw new RuntimeFailure("path", "Rejected relative path: " + relative);
    }

    public static string Combine(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains('\\', StringComparison.Ordinal) || relative.Split('/').Contains("..") || relative.Contains(':', StringComparison.Ordinal))
            throw new RuntimeFailure("path", "Rejected relative path: " + relative);
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var rootFull = Path.GetFullPath(root);
        var prefix = rootFull.EndsWith(Path.DirectorySeparatorChar) ? rootFull : rootFull + Path.DirectorySeparatorChar;
        if (!full.Equals(rootFull, StringComparison.OrdinalIgnoreCase) && !full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new RuntimeFailure("path", "Path escapes the root: " + relative);
        return full;
    }
}

sealed class ExclusiveLock : IDisposable
{
    private readonly FileStream stream;

    public ExclusiveLock(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            // OSがプロセス終了時に解放するロックだけを使う。時間切れやロックファイルの削除では奪わない。
            stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new RuntimeFailure("lock_held", "Another writer holds the lock: " + path + Environment.NewLine + ex.Message);
        }
    }

    public void Dispose() => stream.Dispose();
}
