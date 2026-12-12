using System.Diagnostics;
using System.Text;

namespace BotRuntime;

sealed record GitResult(int Code, string Stdout, string Stderr);

static class GitProcess
{
    // 本文の更新だけでは一覧の前提を失わないよう、直下の名前と種別だけを提示・照合する。
    public static Task<GitResult> ListTreeAsync(string repository, string revision, string path) =>
        RunAsync(repository, "-c", "core.quotePath=false", "ls-tree", "--format=%(objecttype)%x09%(path)",
            revision + ":" + (path == "." ? "" : path));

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
        var rootFull = Path.GetFullPath(root);
        var full = Path.GetFullPath(Path.Combine(rootFull, relative.Replace('/', Path.DirectorySeparatorChar)));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!IsUnderRoot(rootFull, full, comparison))
            throw new RuntimeFailure("path", "Path escapes the root: " + relative);

        // Reject symlinks/reparse points under root (including dangling links) whose targets escape root.
        var rootResolved = ResolveFinalTarget(rootFull);
        var rel = Path.GetRelativePath(rootFull, full);
        if (rel != ".")
        {
            var probe = rootFull;
            foreach (var segment in rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (string.IsNullOrEmpty(segment) || segment == ".") continue;
                probe = Path.Combine(probe, segment);
                if (!IsLinkOrReparsePoint(probe)) continue;
                var resolved = ResolveFinalTarget(probe)
                    ?? throw new RuntimeFailure("path", "Symlink escapes or is dangling inside root: " + relative);
                if (!IsUnderRoot(rootFull, resolved, comparison) && (rootResolved is null || !IsUnderRoot(rootResolved, resolved, comparison)))
                    throw new RuntimeFailure("path", "Symlink escapes the root: " + relative);
            }
        }
        return full;
    }

    private static bool IsUnderRoot(string rootFull, string candidateFull, StringComparison comparison)
    {
        var trimmedRoot = rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var prefix = trimmedRoot + Path.DirectorySeparatorChar;
        return candidateFull.Equals(trimmedRoot, comparison) || candidateFull.StartsWith(prefix, comparison);
    }

    private static bool IsLinkOrReparsePoint(string path)
    {
        try
        {
            if (new FileInfo(path).LinkTarget is not null) return true;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        try
        {
            if (new DirectoryInfo(path).LinkTarget is not null) return true;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return ((TryGetAttributes(path) ?? 0) & FileAttributes.ReparsePoint) != 0;
    }

    private static FileAttributes? TryGetAttributes(string path)
    {
        try
        {
            return File.Exists(path) || Directory.Exists(path) ? File.GetAttributes(path) : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static string? ResolveFinalTarget(string path)
    {
        try
        {
            FileSystemInfo? info = Directory.Exists(path)
                ? new DirectoryInfo(path)
                : File.Exists(path) ? new FileInfo(path) : null;
            if (info is null) return null;
            if ((info.Attributes & FileAttributes.ReparsePoint) == 0) return Path.GetFullPath(path);
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            return target is null ? null : Path.GetFullPath(target.FullName);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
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
