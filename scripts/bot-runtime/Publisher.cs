using System.Text;
using System.Text.Json.Nodes;

namespace BotRuntime;

sealed record MemoryMerge(string Writer, string Resource, JsonArray Edits);

sealed record WorkspaceMemoryMerge(string Resource, string BaseSha256, IReadOnlyList<LineHunkPatch> Hunks, bool EditedTrailingNewline);

sealed record PublishRequest(
    string IntakeId,
    string TransactionId,
    string ContentHash,
    IReadOnlyDictionary<string, string> Writes,
    IReadOnlyDictionary<string, string> RequiredHashes,
    MemoryMerge? Merge = null,
    IReadOnlyList<WorkspaceMemoryMerge>? WorkspaceMerges = null);

sealed record PublishOutcome(string Status, string? Commit);

sealed class Publisher
{
    private readonly BotCatalog catalog;
    private readonly string dataRoot;
    private readonly string remote;
    private readonly string branch;
    private readonly string cache;
    private readonly Func<Task>? beforePush;

    public Publisher(BotCatalog catalog, string dataRoot, string remote, string branch, Func<Task>? beforePush)
    {
        this.catalog = catalog;
        this.dataRoot = dataRoot;
        this.remote = remote;
        this.branch = branch;
        cache = Path.Combine(dataRoot, "cache");
        this.beforePush = beforePush;
    }

    public async Task<string> ReadOriginTextAsync(string relative)
    {
        return await TryReadOriginTextAsync(relative)
            ?? throw new RuntimeFailure("read_failed", "Published file is missing: " + relative);
    }

    public async Task<string?> TryReadOriginTextAsync(string relative)
    {
        await EnsureCacheAsync();
        await EnsureRemoteAsync();
        await GitProcess.RequiredAsync(cache, "fetch", "origin", branch);
        var listing = await GitProcess.RunAsync(cache, "ls-tree", "--name-only", "origin/" + branch, "--", relative);
        if (listing.Code != 0)
            throw new RuntimeFailure("git", "ls-tree --name-only\n" + listing.Stdout + listing.Stderr);
        if (string.IsNullOrWhiteSpace(listing.Stdout))
            return null;
        var result = await GitProcess.RunAsync(cache, "show", "origin/" + branch + ":" + relative);
        if (result.Code != 0)
            throw new RuntimeFailure("git", "show " + relative + "\n" + result.Stdout + result.Stderr);
        return NormalizeText(result.Stdout);
    }

    public async Task<string> SnapshotAsync()
    {
        using var guard = new ExclusiveLock(Path.Combine(dataRoot, "locks", "publish.lock"));
        await EnsureCacheAsync();
        await EnsureRemoteAsync();
        await GitProcess.RequiredAsync(cache, "fetch", "origin", branch);
        return await GitProcess.RequiredAsync(cache, "rev-parse", "origin/" + branch);
    }

    public async Task<IReadOnlyList<string>> ListOriginPathsAsync(string prefix)
    {
        await EnsureCacheAsync();
        await EnsureRemoteAsync();
        await GitProcess.RequiredAsync(cache, "fetch", "origin", branch);
        var result = await GitProcess.RunAsync(cache, "ls-tree", "-r", "--name-only", "origin/" + branch, prefix);
        if (result.Code != 0) return [];
        return result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public async Task<PublishOutcome> PublishAsync(PublishRequest request)
    {
        using var _ = new ExclusiveLock(Path.Combine(dataRoot, "locks", "publish.lock"));
        await EnsureCacheAsync();
        await EnsureRemoteAsync();
        await GitProcess.RequiredAsync(cache, "fetch", "origin", branch);
        if (await FindRemoteTransactionAsync(request) is string existing) return new PublishOutcome("published", existing);
        var worktree = await EnsureWorktreeAsync(request.IntakeId);
        await EnsureBaseAsync(worktree, request);
        await VerifyRequiredAsync(request);
        var local = await AlignWorktreeAsync(worktree, request);
        if (beforePush is not null) await beforePush();
        await GitProcess.RequiredAsync(cache, "fetch", "origin", branch);
        if (!await RequiredMatchAsync(request.RequiredHashes))
            throw new RuntimeFailure("premise_changed", "A read dependency changed before push: " + request.TransactionId);
        if (await FindRemoteTransactionAsync(request) is string raced) return new PublishOutcome("published", raced);
        var pushed = await PushAsync(worktree);
        if (await FindRemoteTransactionAsync(request) is string adopted) return new PublishOutcome("published", adopted);
        if (pushed.Code == 0) return new PublishOutcome("published", local);
        if (!IsNonFastForward(pushed))
            throw new RuntimeFailure("publication_blocked", "Push failed." + Environment.NewLine + pushed.Stdout + pushed.Stderr);
        return await RebaselineOnceAsync(worktree, request);
    }

    private async Task EnsureCacheAsync()
    {
        if (Directory.Exists(Path.Combine(cache, ".git"))) return;
        Directory.CreateDirectory(dataRoot);
        await GitProcess.RequiredAsync(dataRoot, "clone", "--branch", branch, remote, cache);
    }

    private async Task EnsureRemoteAsync()
    {
        var actual = await GitProcess.RequiredAsync(cache, "remote", "get-url", "origin");
        if (!RemotesMatch(actual, remote))
            throw new RuntimeFailure("remote_mismatch", "Origin does not match the adopted remote.");
    }

    private async Task<string> EnsureWorktreeAsync(string intakeId)
    {
        var path = Path.Combine(dataRoot, "worktrees", intakeId);
        if (!File.Exists(Path.Combine(path, ".git")) && !Directory.Exists(Path.Combine(path, ".git")))
            await GitProcess.RequiredAsync(cache, "worktree", "add", "--detach", path, "origin/" + branch);
        return path;
    }

    private async Task EnsureBaseAsync(string worktree, PublishRequest request)
    {
        var porcelain = await GitProcess.RequiredAsync(worktree, "status", "--porcelain");
        if (!string.IsNullOrWhiteSpace(porcelain))
            throw new RuntimeFailure("workspace_dirty", "Publication worktree has unrelated changes." + Environment.NewLine + porcelain);
        var head = await GitProcess.RequiredAsync(worktree, "rev-parse", "HEAD");
        var origin = await GitProcess.RequiredAsync(worktree, "rev-parse", "origin/" + branch);
        if (head == origin) return;
        var ahead = await GitProcess.RequiredAsync(worktree, "rev-list", "--count", "origin/" + branch + "..HEAD");
        if (ahead == "0")
        {
            // 自分のcommitが無い作業樹だけを公開先の先端へ合わせる。固有のcommitは捨てない。
            await GitProcess.RequiredAsync(worktree, "reset", "--hard", "origin/" + branch);
            return;
        }
        var subject = await GitProcess.RequiredAsync(worktree, "log", "-1", "--format=%s");
        if (ahead == "1" && subject.Contains(request.TransactionId, StringComparison.Ordinal)) return;
        throw new RuntimeFailure("unpublished_history", "Publication worktree has an unrelated unpublished commit.");
    }

    private async Task<string> AlignWorktreeAsync(string worktree, PublishRequest request)
    {
        var head = await GitProcess.RequiredAsync(worktree, "rev-parse", "HEAD");
        var origin = await GitProcess.RequiredAsync(worktree, "rev-parse", "origin/" + branch);
        if (head != origin)
        {
            await RequireSameCommitContentAsync(worktree, "HEAD", request);
            return head;
        }
        var merged = await ApplyMemoryEditsAsync(request, head);
        Apply(worktree, merged.Writes);
        var add = new List<string> { "add", "--" };
        add.AddRange(merged.Writes.Keys);
        await GitProcess.RequiredAsync(worktree, add.ToArray());
        var staged = await GitProcess.RequiredAsync(worktree, "diff", "--cached", "--name-only");
        if (string.IsNullOrWhiteSpace(staged))
            throw new RuntimeFailure("empty_publication", "Publication did not change any file.");
        await GitProcess.RequiredAsync(worktree, "commit", "-m", "bot-runtime " + request.TransactionId + " " + request.ContentHash);
        return await GitProcess.RequiredAsync(worktree, "rev-parse", "HEAD");
    }

    private async Task<PublishOutcome> RebaselineOnceAsync(string worktree, PublishRequest request)
    {
        await GitProcess.RequiredAsync(cache, "fetch", "origin", branch);
        if (await FindRemoteTransactionAsync(request) is string existing) return new PublishOutcome("published", existing);
        var revision = await GitProcess.RequiredAsync(cache, "rev-parse", "origin/" + branch);
        if (!await RequiredMatchAsync(request.RequiredHashes, revision))
            throw new RuntimeFailure("premise_changed", "A read dependency changed during publication: " + request.TransactionId);
        var rebased = await ApplyMemoryEditsAsync(request, revision);
        var original = await GitProcess.RequiredAsync(worktree, "rev-parse", "HEAD");
        // 元commitを回復用refへ残してから、公開先の先端へ同じ変更集合を載せ直す。
        await GitProcess.RequiredAsync(worktree, "update-ref", $"refs/bot-runtime/recovery-commits/{request.TransactionId}/{original}", original);
        await GitProcess.RequiredAsync(worktree, "reset", "--hard", revision);
        Apply(worktree, rebased.Writes);
        var add = new List<string> { "add", "--" };
        add.AddRange(rebased.Writes.Keys);
        await GitProcess.RequiredAsync(worktree, add.ToArray());
        await GitProcess.RequiredAsync(worktree, "commit", "-m", "bot-runtime " + request.TransactionId + " " + request.ContentHash);
        var pushed = await PushAsync(worktree);
        if (await FindRemoteTransactionAsync(request) is string adopted) return new PublishOutcome("published", adopted);
        if (pushed.Code != 0)
            throw new RuntimeFailure("publication_blocked", "Rebased push failed." + Environment.NewLine + pushed.Stdout + pushed.Stderr);
        return new PublishOutcome("published", await GitProcess.RequiredAsync(worktree, "rev-parse", "HEAD"));
    }

    private async Task<PublishRequest> ApplyMemoryEditsAsync(PublishRequest request, string revision)
    {
        var currentRequest = request;
        if (currentRequest.Merge is { } merge)
        {
            var resource = merge.Resource;
            var path = catalog.GetResource(resource).RelativePath;
            var current = await GitProcess.RunAsync(cache, "show", revision + ":" + path);
            if (current.Code != 0) throw new RuntimeFailure("premise_changed", "Memory resource is missing: " + resource);
            var texts = new Dictionary<string, string> { [resource] = NormalizeText(current.Stdout) };
            var text = texts[resource];
            foreach (var edit in merge.Edits.Cast<JsonObject>())
            {
                var anchor = JsonHelp.RequiredString(edit, "before");
                var offset = text.IndexOf(anchor, StringComparison.Ordinal);
                var end = offset + anchor.Length;
                if (offset < 0 || (offset == 0 ? "\n" : text.Substring(offset - 1, 1)) != edit["left_boundary"]?.ToString() ||
                    (end == text.Length ? "\n" : text.Substring(end, 1)) != edit["right_boundary"]?.ToString())
                    throw new RuntimeFailure("premise_changed", "The feedback target changed before publication.");
            }
            var merged = MemoryDiff.Apply(catalog, catalog.GetBot(merge.Writer), texts, merge.Edits, ["intake", "result"]);
            currentRequest = currentRequest with { Writes = new Dictionary<string, string>(currentRequest.Writes) { [path] = merged[resource] } };
        }
        if (currentRequest.WorkspaceMerges is { Count: > 0 } workspaceMerges)
        {
            var updatedWrites = new Dictionary<string, string>(currentRequest.Writes, StringComparer.Ordinal);
            foreach (var wsMerge in workspaceMerges)
            {
                var path = catalog.GetResource(wsMerge.Resource).RelativePath;
                var current = await GitProcess.RunAsync(cache, "show", revision + ":" + path);
                if (current.Code != 0)
                    throw new RuntimeFailure("premise_changed", "Memory resource is missing: " + wsMerge.Resource);
                var remoteText = NormalizeText(current.Stdout);
                if (updatedWrites.ContainsKey(path) && Hashing.Sha256(remoteText) == wsMerge.BaseSha256) continue;
                updatedWrites[path] = WorkspaceMemoryDiff.Apply(remoteText, wsMerge.Hunks, wsMerge.EditedTrailingNewline);
            }
            currentRequest = currentRequest with { Writes = updatedWrites };
        }
        return currentRequest;
    }

    private async Task VerifyRequiredAsync(PublishRequest request)
    {
        if (!await RequiredMatchAsync(request.RequiredHashes))
            throw new RuntimeFailure("premise_changed", "A read dependency no longer matches the publication base.");
    }

    private async Task<bool> RequiredMatchAsync(IReadOnlyDictionary<string, string> required, string? revision = null)
    {
        foreach (var pair in required)
        {
            if (pair.Value.StartsWith("tree:", StringComparison.Ordinal))
            {
                var listing = await GitProcess.ListTreeAsync(cache, revision ?? "origin/" + branch, pair.Key);
                if (listing.Code != 0 || "tree:" + Hashing.Sha256(listing.Stdout) != pair.Value) return false;
            }
            else if (!string.Equals(await BlobHashAsync(pair.Key, revision), pair.Value, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private async Task<string> BlobHashAsync(string relative, string? revision)
    {
        var result = await GitProcess.RunAsync(cache, "show", (revision ?? "origin/" + branch) + ":" + relative);
        if (result.Code != 0) return "missing";
        return Hashing.Sha256(NormalizeText(result.Stdout));
    }

    private async Task<string?> FindRemoteTransactionAsync(PublishRequest request)
    {
        var path = "runtime/publications/" + request.TransactionId + ".json";
        var result = await GitProcess.RunAsync(cache, "show", "origin/" + branch + ":" + path);
        if (result.Code != 0) return null;
        var json = JsonHelp.ParseObject(result.Stdout);
        if (JsonHelp.RequiredString(json, "content_hash") != request.ContentHash)
            throw new RuntimeFailure("transaction_conflict", "The same transaction id was published with different content.");
        return await GitProcess.RequiredAsync(cache, "rev-parse", "origin/" + branch);
    }

    private async Task RequireSameCommitContentAsync(string worktree, string revision, PublishRequest request)
    {
        var path = "runtime/publications/" + request.TransactionId + ".json";
        var result = await GitProcess.RunAsync(worktree, "show", revision + ":" + path);
        if (result.Code != 0)
            throw new RuntimeFailure("unpublished_history", "Unpublished commit is not the transaction being published.");
        var json = JsonHelp.ParseObject(result.Stdout);
        if (JsonHelp.RequiredString(json, "content_hash") != request.ContentHash)
            throw new RuntimeFailure("transaction_conflict", "The local transaction commit has different content.");
    }

    private async Task<GitResult> PushAsync(string worktree) =>
        await GitProcess.RunAsync(worktree, "push", "origin", "HEAD:refs/heads/" + branch);

    private static void Apply(string worktree, IReadOnlyDictionary<string, string> writes)
    {
        foreach (var pair in writes)
        {
            var path = PathSafety.Combine(worktree, pair.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, NormalizeText(pair.Value), new UTF8Encoding(false));
        }
    }

    private static string NormalizeText(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static bool IsNonFastForward(GitResult result)
    {
        // hookの拒否も [rejected] を含む。先に進んだ無関係なcommitだけを載せ直す。
        var text = result.Stdout + result.Stderr;
        if (text.Contains("hook declined", StringComparison.OrdinalIgnoreCase)) return false;
        return text.Contains("non-fast-forward", StringComparison.OrdinalIgnoreCase)
            || text.Contains("fetch first", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool RemotesMatch(string actual, string expected)
    {
        var a = actual.Trim().TrimEnd('/');
        var e = expected.Trim().TrimEnd('/');
        if (Uri.TryCreate(a, UriKind.Absolute, out var ua) && !ua.IsFile &&
            Uri.TryCreate(e, UriKind.Absolute, out var ue) && !ue.IsFile)
        {
            return string.Equals(ua.Scheme, ue.Scheme, StringComparison.OrdinalIgnoreCase)
                && string.Equals(ua.Host, ue.Host, StringComparison.OrdinalIgnoreCase)
                && ua.Port == ue.Port
                && string.Equals(ua.AbsolutePath.TrimEnd('/'), ue.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal);
        }
        if (a.Contains("://", StringComparison.Ordinal) || e.Contains("://", StringComparison.Ordinal) ||
            LooksLikeScpRemote(a) || LooksLikeScpRemote(e))
        {
            return string.Equals(a, e, StringComparison.Ordinal);
        }
        var normA = Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace('\\', '/');
        var normE = Path.GetFullPath(e).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace('\\', '/');
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(normA, normE, comparison);
    }

    private static bool LooksLikeScpRemote(string value)
    {
        if (Path.IsPathRooted(value)) return false;
        var colon = value.IndexOf(':');
        if (colon <= 1) return false;
        var slash = value.IndexOf('/');
        return slash < 0 || colon < slash;
    }
}
