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
