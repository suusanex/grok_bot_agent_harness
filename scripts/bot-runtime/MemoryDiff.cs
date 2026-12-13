using System.Text;
using System.Text.Json.Nodes;

namespace BotRuntime;

static class MemoryDiff
{
    public static Dictionary<string, string> Apply(BotCatalog catalog, BotDefinition bot, IReadOnlyDictionary<string, string> baseTexts, JsonArray updates, IReadOnlyCollection<string> evidenceRefs)
    {
        var edits = new List<PlannedEdit>();
        foreach (var node in updates)
        {
            var update = node as JsonObject ?? throw new RuntimeFailure("memory", "A memory update must be an object.");
            var resourceId = JsonHelp.RequiredString(update, "resource_id");
            var resource = catalog.GetResource(resourceId);
            if (!resource.Writers.Contains(bot.BotId))
                throw new RuntimeFailure("memory_forbidden", "Bot cannot write resource: " + resourceId);
            if (!bot.Resources.Contains(resourceId))
                throw new RuntimeFailure("memory_forbidden", "Resource is outside the bot view: " + resourceId);
            var before = JsonHelp.RequiredString(update, "before");
            if (!update.TryGetPropertyValue("after", out var afterNode) || afterNode is not JsonValue afterValue || !afterValue.TryGetValue<string>(out var after))
                throw new RuntimeFailure("memory", "Memory update after must be a string.");
            var sources = JsonHelp.RequiredArray(update, "sources");
            if (sources.Count == 0) throw new RuntimeFailure("memory_source", "Memory update requires a source.");
            foreach (var source in sources)
            {
                if (source is not JsonValue sourceVal || !sourceVal.TryGetValue<string>(out var sourceId) || string.IsNullOrWhiteSpace(sourceId))
                    throw new RuntimeFailure("memory_source", "Memory update source must be a non-empty string.");
                if (!evidenceRefs.Contains(sourceId))
                    throw new RuntimeFailure("memory_source", "Source is not preserved evidence: " + sourceId);
            }
            if (!baseTexts.TryGetValue(resourceId, out var text))
                throw new RuntimeFailure("memory", "Base text is missing: " + resourceId);
            var first = text.IndexOf(before, StringComparison.Ordinal);
            var second = first < 0 ? -1 : text.IndexOf(before, first + 1, StringComparison.Ordinal);
            if (first < 0 || second >= 0)
                throw new RuntimeFailure("memory_anchor", "Memory before must occur exactly once: " + resourceId);
            edits.Add(new PlannedEdit(resourceId, first, first + before.Length, after));
        }

        var result = new Dictionary<string, string>(baseTexts, StringComparer.Ordinal);
        foreach (var group in edits.GroupBy(edit => edit.ResourceId))
        {
            var ordered = group.OrderBy(edit => edit.Start).ToArray();
            for (var i = 1; i < ordered.Length; i++)
            {
                if (ordered[i].Start < ordered[i - 1].End)
                    throw new RuntimeFailure("memory_overlap", "Memory updates overlap: " + group.Key);
            }
            var text = baseTexts[group.Key];
            foreach (var edit in ordered.OrderByDescending(edit => edit.Start))
                text = string.Concat(text.AsSpan(0, edit.Start), edit.After, text.AsSpan(edit.End));
            result[group.Key] = text;
        }
        return result;
    }

    private sealed record PlannedEdit(string ResourceId, int Start, int End, string After);
}

sealed record LineHunkPatch(
    int BaseStart,
    int BaseCount,
    string[] BeforeContext,
    string[] TargetLines,
    string[] AfterContext,
    string[] AfterLines,
    bool IsBof,
    bool IsEof);

static class WorkspaceMemoryDiff
{
    public static (IReadOnlyList<LineHunkPatch> Hunks, bool EditedTrailingNewline) Extract(string baseText, string editedText)
    {
        var (baseLines, _) = SplitLines(baseText);
        var (editLines, editTrailing) = SplitLines(editedText);
        var hunks = ComputeRawHunks(baseLines, editLines);
        var patches = new List<LineHunkPatch>(hunks.Count);
        foreach (var (baseStart, baseCount, editStart, editCount) in hunks)
        {
            var afterLines = editLines[editStart..(editStart + editCount)];
            if (baseCount > 0)
            {
                var target = baseLines[baseStart..(baseStart + baseCount)];
                var (left, right) = ExpandToUnique(baseLines, baseStart, baseCount);
                patches.Add(new LineHunkPatch(
                    baseStart,
                    baseCount,
                    baseLines[(baseStart - left)..baseStart],
                    target,
                    baseLines[(baseStart + baseCount)..(baseStart + baseCount + right)],
                    afterLines,
                    baseStart == 0,
                    baseStart + baseCount == baseLines.Length));
            }
            else
            {
                var isBof = baseStart == 0;
                var isEof = baseStart == baseLines.Length;
                var beforeCtx = isBof ? [] : UniquePrefixContext(baseLines, baseStart);
                var afterCtx = isEof ? [] : UniqueSuffixContext(baseLines, baseStart);
                patches.Add(new LineHunkPatch(
                    baseStart,
                    0,
                    beforeCtx,
                    [],
                    afterCtx,
                    afterLines,
                    isBof,
                    isEof));
            }
        }
        return (patches, editTrailing);
    }

    public static string Apply(string remoteText, IReadOnlyList<LineHunkPatch> patches, bool editedTrailingNewline)
    {
        var (remoteLines, remoteTrailing) = SplitLines(remoteText);
        if (patches.Count == 0)
            return JoinLines(remoteLines, editedTrailingNewline);
        if (remoteLines.Length == 0 && patches.Count == 1 && patches[0].BaseCount == 0)
            return JoinLines(patches[0].AfterLines, editedTrailingNewline);

        var operations = new List<(int Start, int Count, string[] Replacement)>(patches.Count);
        foreach (var patch in patches)
        {
            if (patch.BaseCount > 0)
            {
                var pos = FindSingleSequence(remoteLines, patch.BeforeContext, patch.TargetLines, patch.AfterContext);
                if (pos < 0)
                    throw new RuntimeFailure("premise_changed", "The edited memory lines changed before publication.");
                operations.Add((pos + patch.BeforeContext.Length, patch.TargetLines.Length, patch.AfterLines));
            }
            else if (patch.IsBof && patch.IsEof)
            {
                // Empty base file: append at EOF if concurrent edits already populated the remote file.
                operations.Add((remoteLines.Length, 0, patch.AfterLines));
            }
            else if (patch.IsEof)
            {
                var beforeStart = FindSingleSubsequence(remoteLines, patch.BeforeContext, 0, remoteLines.Length);
                if (beforeStart < 0)
                    throw new RuntimeFailure("premise_changed", "The preceding memory lines changed before publication.");
                operations.Add((remoteLines.Length, 0, patch.AfterLines));
            }
            else if (patch.IsBof)
            {
                var afterStart = FindSingleSubsequence(remoteLines, patch.AfterContext, 0, remoteLines.Length);
                if (afterStart < 0)
                    throw new RuntimeFailure("premise_changed", "The following memory lines changed before publication.");
                operations.Add((0, 0, patch.AfterLines));
            }
            else
            {
                var adjacent = FindSingleSequence(remoteLines, patch.BeforeContext, [], patch.AfterContext);
                if (adjacent >= 0)
                {
                    operations.Add((adjacent + patch.BeforeContext.Length, 0, patch.AfterLines));
                    continue;
                }
                var beforeStart = FindSingleSubsequence(remoteLines, patch.BeforeContext, 0, remoteLines.Length);
                if (beforeStart < 0)
                    throw new RuntimeFailure("premise_changed", "The preceding memory context changed before publication.");
                var afterMin = beforeStart + patch.BeforeContext.Length;
                var afterStart = FindSingleSubsequence(remoteLines, patch.AfterContext, afterMin, remoteLines.Length);
                if (afterStart < 0)
                    throw new RuntimeFailure("premise_changed", "The following memory context changed before publication.");
                operations.Add((afterStart, 0, patch.AfterLines));
            }
        }

        var ordered = operations.OrderBy(op => op.Start).ThenBy(op => op.Count).ToArray();
        for (var i = 1; i < ordered.Length; i++)
        {
            if (ordered[i].Start < ordered[i - 1].Start + ordered[i - 1].Count)
                throw new RuntimeFailure("premise_changed", "Memory edits overlap after concurrent update.");
        }

        var list = remoteLines.ToList();
        for (var i = ordered.Length - 1; i >= 0; i--)
        {
            var op = ordered[i];
            if (op.Count > 0) list.RemoveRange(op.Start, op.Count);
            if (op.Replacement.Length > 0) list.InsertRange(op.Start, op.Replacement);
        }
        return JoinLines(list.ToArray(), remoteTrailing || editedTrailingNewline);
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static (string[] Lines, bool TrailingNewline) SplitLines(string text)
    {
        var norm = Normalize(text);
        if (norm.Length == 0) return ([], false);
        var trailing = norm.EndsWith('\n');
        var body = trailing ? norm[..^1] : norm;
        return (body.Split('\n'), trailing);
    }

    private static string JoinLines(string[] lines, bool trailingNewline) =>
        lines.Length == 0 ? "" : string.Join('\n', lines) + (trailingNewline ? "\n" : "");

    private static List<(int BaseStart, int BaseCount, int EditStart, int EditCount)> ComputeRawHunks(string[] baseLines, string[] editLines)
    {
        var prefix = 0;
        while (prefix < baseLines.Length && prefix < editLines.Length &&
               string.Equals(baseLines[prefix], editLines[prefix], StringComparison.Ordinal))
            prefix++;

        var suffix = 0;
        while (suffix < baseLines.Length - prefix && suffix < editLines.Length - prefix &&
               string.Equals(baseLines[baseLines.Length - 1 - suffix], editLines[editLines.Length - 1 - suffix], StringComparison.Ordinal))
            suffix++;

        var m = baseLines.Length - prefix - suffix;
        var n = editLines.Length - prefix - suffix;
        if (m == 0 && n == 0) return [];
        if (m == 0 || n == 0 || (long)m * n > 16_000_000)
            return [(prefix, m, prefix, n)];

        var dp = new int[m + 1, n + 1];
        for (var i = m - 1; i >= 0; i--)
        {
            for (var j = n - 1; j >= 0; j--)
            {
                dp[i, j] = string.Equals(baseLines[prefix + i], editLines[prefix + j], StringComparison.Ordinal)
                    ? dp[i + 1, j + 1] + 1
                    : Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }
        }

        var anchors = new List<(int Bi, int Ei)>();
        int x = 0, y = 0;
        while (x < m && y < n)
        {
            if (string.Equals(baseLines[prefix + x], editLines[prefix + y], StringComparison.Ordinal))
            {
                anchors.Add((prefix + x, prefix + y));
                x++;
                y++;
            }
            else if (dp[x + 1, y] >= dp[x, y + 1]) x++;
            else y++;
        }
        anchors.Add((baseLines.Length - suffix, editLines.Length - suffix));

        var hunks = new List<(int BaseStart, int BaseCount, int EditStart, int EditCount)>();
        var curB = prefix;
        var curE = prefix;
        foreach (var (ab, ae) in anchors)
        {
            if (ab > curB || ae > curE)
                hunks.Add((curB, ab - curB, curE, ae - curE));
            curB = ab + 1;
            curE = ae + 1;
        }
        return hunks;
    }

    private static (int Left, int Right) ExpandToUnique(string[] lines, int start, int count)
    {
        int left = 0, right = 0;
        while (true)
        {
            var slice = lines[(start - left)..(start + count + right)];
            if (CountSubsequence(lines, slice, 0, lines.Length) == 1)
                return (left, right);
            var canLeft = start - left > 0;
            var canRight = start + count + right < lines.Length;
            if (!canLeft && !canRight) return (left, right);
            if (canLeft) left++;
            if (canRight && CountSubsequence(lines, lines[(start - left)..(start + count + right)], 0, lines.Length) != 1) right++;
        }
    }

    private static string[] UniquePrefixContext(string[] lines, int endExclusive)
    {
        for (var len = 1; len <= endExclusive; len++)
        {
            var slice = lines[(endExclusive - len)..endExclusive];
            if (CountSubsequence(lines, slice, 0, lines.Length) == 1) return slice;
        }
        return lines[0..endExclusive];
    }

    private static string[] UniqueSuffixContext(string[] lines, int startInclusive)
    {
        for (var len = 1; len <= lines.Length - startInclusive; len++)
        {
            var slice = lines[startInclusive..(startInclusive + len)];
            if (CountSubsequence(lines, slice, 0, lines.Length) == 1) return slice;
        }
        return lines[startInclusive..];
    }

    private static int FindSingleSequence(string[] haystack, string[] before, string[] target, string[] after)
    {
        var combined = new string[before.Length + target.Length + after.Length];
        before.CopyTo(combined, 0);
        target.CopyTo(combined, before.Length);
        after.CopyTo(combined, before.Length + target.Length);
        return FindSingleSubsequence(haystack, combined, 0, haystack.Length);
    }

    private static int FindSingleSubsequence(string[] haystack, string[] needle, int rangeStart, int rangeEnd)
    {
        if (needle.Length == 0) return -1;
        var found = -1;
        for (var i = rangeStart; i <= rangeEnd - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (!string.Equals(haystack[i + j], needle[j], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }
            if (!match) continue;
            if (found >= 0) return -1;
            found = i;
        }
        return found;
    }

    private static int CountSubsequence(string[] haystack, string[] needle, int rangeStart, int rangeEnd)
    {
        if (needle.Length == 0) return 0;
        var count = 0;
        for (var i = rangeStart; i <= rangeEnd - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (!string.Equals(haystack[i + j], needle[j], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }
            if (match) count++;
        }
        return count;
    }
}

static class DecisionInspect
{
    public static string Hash(JsonObject decision)
    {
        var canonical = new JsonObject
        {
            ["reason"] = JsonHelp.RequiredString(decision, "reason"),
            ["facts"] = CopyNodes(JsonHelp.RequiredArray(decision, "facts")),
            ["continuation"] = JsonHelp.RequiredString(decision, "continuation"),
            ["memory_updates"] = CanonicalUpdates(JsonHelp.RequiredArray(decision, "memory_updates")),
            ["operations"] = CanonicalOperations(JsonHelp.RequiredArray(decision, "operations"))
        };
        return Hashing.Sha256(canonical.ToJsonString());
    }

    private static JsonArray CopyNodes(JsonArray source)
    {
        var copy = new JsonArray();
        foreach (var node in source)
            copy.Add(node is null ? null : JsonNode.Parse(node.ToJsonString()));
        return copy;
    }

    private static JsonArray CanonicalUpdates(JsonArray updates)
    {
        var copies = updates.Select(node => JsonHelp.ParseObject(node!.ToJsonString())).OrderBy(item => JsonHelp.RequiredString(item, "resource_id") + "\n" + JsonHelp.RequiredString(item, "before"), StringComparer.Ordinal);
        return new JsonArray(copies.Select(item => (JsonNode)item).ToArray());
    }

    private static JsonArray CanonicalOperations(JsonArray operations)
    {
        var copies = new List<JsonObject>();
        foreach (var node in operations)
        {
            var operation = node as JsonObject ?? throw new RuntimeFailure("decision", "An operation must be an object.");
            copies.Add(new JsonObject
            {
                ["local_key"] = JsonHelp.RequiredString(operation, "local_key"),
                ["capability_id"] = JsonHelp.RequiredString(operation, "capability_id"),
                ["arguments"] = JsonHelp.CloneObject(JsonHelp.RequiredObject(operation, "arguments"))
            });
        }
        // 実行は配列順なので、並びが違えば別の判断である。
        return new JsonArray(copies.Select(item => (JsonNode)item).ToArray());
    }
}
