using System.Text.Json.Nodes;

namespace BotRuntime;

// 利用側カタログで宣言したBot・記憶資源と、共通Runtimeの組み込み能力を組み合わせて許可境界を強制する。
sealed class BotCatalog
{
    internal const string ContractVersion = "issue23-runtime-2";

    private static readonly CapabilityDefinition[] BuiltInCapabilities =
    [
        new("notion-fetch", CapabilityEffect.Read, ["target"],
            "起動元BotのNotion接続による指定ページの指定範囲読取。arguments.target は対象と範囲。結果は取得元・範囲・実際の記載（または未取得理由）として返る。"),
        new("x-fetch", CapabilityEffect.Read, ["kind"],
            "起動元Grok BotのX接続による読取専用操作。arguments.kind に \"search\"（Xの投稿検索）・\"bookmarks\"（本人のXブックマーク読取）・\"likes\"（本人のXいいね読取）のいずれかを必須指定し、\"search\" では arguments.query（クエリ・期間・対象アカウント等）、\"bookmarks\"・\"likes\" では arguments.range（件数・期間等の取得範囲）を必須指定する。結果は取得元・範囲・投稿本文・URL・発信者・日時（または利用不能）として返る。"),
        new("notion-question", CapabilityEffect.Write, [],
            "起動元BotのNotion接続による既存質問先への本人向け質問の登録・更新。読取の代用にはせず、既存条件下で arguments に target（対象）と question（質問文）を明示する。"),
        new("notion-append", CapabilityEffect.Write, ["body"],
            "チャットで得た共有可能な記録を起動元Botが指定済みのNotion記録先に追記する。arguments は body（追記する本文）のみ。保存先変更、既存記録の変更・削除は不可。"),
        new("native-reply", CapabilityEffect.Reply, ["body"],
            "起動元Botから本人への返信・通知。outcome を notify にし、arguments.body に本人へ届ける本文を書く。")
    ];

    public IReadOnlyList<ResourceDefinition> Resources { get; }
    public IReadOnlyList<BotDefinition> Bots { get; }

    public BotCatalog(IReadOnlyList<ResourceDefinition> resources, IReadOnlyList<BotDefinition> bots)
    {
        Resources = resources;
        Bots = bots;
    }

    public BotDefinition GetBot(string botId) =>
        Bots.FirstOrDefault(bot => bot.BotId == botId) ?? throw new RuntimeFailure("unknown_bot", "Bot is not registered: " + botId);

    public ResourceDefinition GetResource(string resourceId) =>
        Resources.FirstOrDefault(resource => resource.ResourceId == resourceId) ?? throw new RuntimeFailure("unknown_resource", "Resource is not registered: " + resourceId);

    public static bool IsRegisteredWrite(string capabilityId) =>
        BuiltInCapabilities.Any(item => item.CapabilityId == capabilityId && item.Effect == CapabilityEffect.Write);

    public static CapabilityDefinition GetCapability(string capabilityId) =>
        BuiltInCapabilities.FirstOrDefault(capability => capability.CapabilityId == capabilityId)
            ?? throw new RuntimeFailure("unknown_capability", "Capability is not registered: " + capabilityId);

    public string DescribeCapability(BotDefinition bot, string capabilityId) =>
        bot.CapabilityDescriptions.TryGetValue(capabilityId, out var custom) && !string.IsNullOrWhiteSpace(custom)
            ? custom
            : GetCapability(capabilityId).PromptDescription;

    public static void ValidateArguments(CapabilityDefinition capability, JsonObject arguments)
    {
        bool HasText(string key) =>
            arguments.TryGetPropertyValue(key, out var node)
            && node is JsonValue value
            && value.TryGetValue<string>(out var text)
            && !string.IsNullOrWhiteSpace(text);

        foreach (var name in capability.RequiredArguments)
        {
            if (!HasText(name))
                throw new RuntimeFailure("argument_required", "Missing argument: " + capability.CapabilityId + "." + name);
        }

        if (capability.CapabilityId == "notion-append" && arguments.Count != 1)
            throw new RuntimeFailure("argument_required", "Only body is allowed for notion-append.");

        if (capability.CapabilityId == "x-fetch")
        {
            var kind = arguments["kind"]!.GetValue<string>();
            if (kind is not ("search" or "bookmarks" or "likes"))
                throw new RuntimeFailure("argument_required", "Invalid argument: x-fetch.kind must be search, bookmarks, or likes");
            if (kind == "search" && !HasText("query"))
                throw new RuntimeFailure("argument_required", "Missing argument: x-fetch.query");
            if (kind is "bookmarks" or "likes" && !HasText("range"))
                throw new RuntimeFailure("argument_required", "Missing argument: x-fetch.range");
        }
    }

    public static bool AllowsRegisteredFetch(BotDefinition bot, string? capabilityId)
    {
        if (string.IsNullOrWhiteSpace(capabilityId) || !bot.Capabilities.Contains(capabilityId)) return false;
        var capability = BuiltInCapabilities.FirstOrDefault(item => item.CapabilityId == capabilityId);
        return capability is not null && capability.Effect == CapabilityEffect.Read;
    }

    public IReadOnlyList<ResourceDefinition> Readable(BotDefinition bot) =>
        Resources.Where(resource => bot.Resources.Contains(resource.ResourceId)).ToArray();

    // Supplemental references do not become MemoryDiff targets.
    public IEnumerable<string> ReferencePaths(BotDefinition bot, string workspace)
    {
        foreach (var path in bot.ReferenceFiles)
        {
            var full = PathSafety.Combine(workspace, path);
            if (File.Exists(full)) yield return path;
        }
        foreach (var dir in bot.ReferenceDirectories)
        {
            var full = PathSafety.Combine(workspace, dir.RelativePath);
            if (!Directory.Exists(full)) continue;
            foreach (var path in Directory.EnumerateFiles(full).Order(StringComparer.Ordinal))
            {
                var rel = dir.RelativePath + "/" + Path.GetFileName(path);
                _ = PathSafety.Combine(workspace, rel);
                if (dir.Extensions.Length == 0 || dir.Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                    yield return rel;
            }
        }
    }

    public static BotCatalog Resolve(IReadOnlyDictionary<string, string> flags)
    {
        if (flags.TryGetValue("catalog", out var explicitPath))
        {
            if (string.IsNullOrWhiteSpace(explicitPath))
                throw new RuntimeFailure("usage", "Missing --catalog path.");
            return Load(Path.GetFullPath(explicitPath));
        }

        var defaultPath = Path.Combine(Environment.CurrentDirectory, "bots", "catalog.json");
        if (File.Exists(defaultPath))
            return Load(defaultPath);

        throw new RuntimeFailure("usage", "Catalog not found. Pass --catalog <file> or run from a directory containing bots/catalog.json.");
    }

    public static BotCatalog Load(string path)
    {
        if (!File.Exists(path))
            throw new RuntimeFailure("usage", "Catalog file not found: " + path);

        JsonObject root;
        try
        {
            root = JsonHelp.ParseObject(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or RuntimeFailure)
        {
            throw new RuntimeFailure("catalog_invalid", "Malformed catalog JSON: " + ex.Message);
        }

        if (root.ContainsKey("capabilities"))
            throw new RuntimeFailure("catalog_invalid", "Custom capabilities are not supported; choose from built-in capabilities.");

        var rawResources = RequiredArray(root, "resources");
        if (rawResources.Count == 0)
            throw new RuntimeFailure("catalog_invalid", "Catalog resources must not be empty.");

        var resources = new List<ResourceDefinition>();
        var resourceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in rawResources)
        {
            var item = node as JsonObject ?? throw new RuntimeFailure("catalog_invalid", "Catalog resource entry must be an object.");
            var resourceId = RequiredToken(item, "resource_id");
            if (!resourceIds.Add(resourceId))
                throw new RuntimeFailure("catalog_invalid", "Duplicate resource_id: " + resourceId);
            var relativePath = RequiredStr(item, "path");
            PathSafety.ValidateRelative(relativePath);
            var writers = RequiredStringArray(item, "writers");
            var mergeChatUpdates = OptionalBool(item, "merge_chat_updates", defaultValue: false);
            resources.Add(new ResourceDefinition(resourceId, relativePath, writers, mergeChatUpdates));
        }

        var rawBots = RequiredArray(root, "bots");
        if (rawBots.Count == 0)
            throw new RuntimeFailure("catalog_invalid", "Catalog bots must not be empty.");

        var bots = new List<BotDefinition>();
        var botIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in rawBots)
        {
            var item = node as JsonObject ?? throw new RuntimeFailure("catalog_invalid", "Catalog bot entry must be an object.");
            var botId = RequiredToken(item, "bot_id");
            if (!botIds.Add(botId))
                throw new RuntimeFailure("catalog_invalid", "Duplicate bot_id: " + botId);
            var outreach = RequiredBool(item, "outreach");
            var allowDotExchange = OptionalBool(item, "allow_dot_exchange", defaultValue: false);
            var botResources = RequiredStringArray(item, "resources");
            foreach (var r in botResources)
            {
                if (!resourceIds.Contains(r))
                    throw new RuntimeFailure("catalog_invalid", $"Bot '{botId}' references unknown resource '{r}'.");
            }
            var botCapabilities = RequiredStringArray(item, "capabilities");
            foreach (var c in botCapabilities)
            {
                if (BuiltInCapabilities.All(builtIn => builtIn.CapabilityId != c))
                    throw new RuntimeFailure("catalog_invalid", $"Bot '{botId}' references unknown built-in capability '{c}'.");
            }
            var descriptions = new Dictionary<string, string>(StringComparer.Ordinal);
            if (item.TryGetPropertyValue("capability_descriptions", out var descNode) && descNode is not null)
            {
                if (descNode is not JsonObject descObj)
                    throw new RuntimeFailure("catalog_invalid", $"Bot '{botId}' capability_descriptions must be an object.");
                foreach (var pair in descObj)
                {
                    if (!botCapabilities.Contains(pair.Key, StringComparer.Ordinal))
                        throw new RuntimeFailure("catalog_invalid", $"Bot '{botId}' capability_descriptions key '{pair.Key}' is not in bot.capabilities.");
                    if (pair.Value is not JsonValue val || !val.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text))
                        throw new RuntimeFailure("catalog_invalid", $"Bot '{botId}' capability_descriptions['{pair.Key}'] must be a non-empty string.");
                    descriptions[pair.Key] = text;
                }
            }
            var peerBots = OptionalStringArray(item, "peer_bots");
            var refFiles = OptionalStringArray(item, "reference_files");
            foreach (var rf in refFiles) PathSafety.ValidateRelative(rf);

            var refDirs = new List<ReferenceDirectory>();
            if (item.TryGetPropertyValue("reference_directories", out var dirNode) && dirNode is not null)
            {
                if (dirNode is not JsonArray dirArr)
                    throw new RuntimeFailure("catalog_invalid", $"Bot '{botId}' reference_directories must be an array.");
                foreach (var dNode in dirArr)
                {
                    var dObj = dNode as JsonObject ?? throw new RuntimeFailure("catalog_invalid", $"Bot '{botId}' reference_directories entry must be an object.");
                    var dPath = RequiredStr(dObj, "path");
                    PathSafety.ValidateRelative(dPath);
                    var exts = OptionalStringArray(dObj, "extensions");
                    refDirs.Add(new ReferenceDirectory(dPath, exts));
                }
            }

            var agentPlan = ReadAgentPlan(item, botId, allowDotExchange);

            bots.Add(new BotDefinition(
                botId,
                outreach,
                allowDotExchange,
                botResources,
                botCapabilities,
                descriptions,
                peerBots,
                refFiles,
                refDirs.ToArray(),
                agentPlan));
        }

        foreach (var resource in resources)
        {
            foreach (var writer in resource.Writers)
            {
                if (!botIds.Contains(writer))
                    throw new RuntimeFailure("catalog_invalid", $"Resource '{resource.ResourceId}' writer '{writer}' is not a defined bot.");
            }
        }
        foreach (var bot in bots)
        {
            foreach (var peer in bot.PeerBots)
            {
                if (!botIds.Contains(peer))
                    throw new RuntimeFailure("catalog_invalid", $"Bot '{bot.BotId}' peer_bot '{peer}' is not a defined bot.");
            }
        }

        return new BotCatalog(resources.ToArray(), bots.ToArray());
    }

    private static string RequiredStr(JsonObject obj, string name)
    {
        try { return JsonHelp.RequiredString(obj, name); }
        catch (RuntimeFailure ex) { throw new RuntimeFailure("catalog_invalid", ex.Message); }
    }

    private static string RequiredToken(JsonObject obj, string name)
    {
        var value = RequiredStr(obj, name);
        if (value is "." or ".." || value.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')))
            throw new RuntimeFailure("catalog_invalid", $"Invalid {name}: '{value}'");
        return value;
    }

    private static JsonArray RequiredArray(JsonObject obj, string name)
    {
        try { return JsonHelp.RequiredArray(obj, name); }
        catch (RuntimeFailure ex) { throw new RuntimeFailure("catalog_invalid", ex.Message); }
    }

    private static bool RequiredBool(JsonObject obj, string name)
    {
        if (!obj.TryGetPropertyValue(name, out var node) || node is not JsonValue val || !val.TryGetValue<bool>(out var flag))
            throw new RuntimeFailure("catalog_invalid", "Missing boolean property: " + name);
        return flag;
    }

    private static bool OptionalBool(JsonObject obj, string name, bool defaultValue)
    {
        if (!obj.TryGetPropertyValue(name, out var node) || node is null) return defaultValue;
        if (node is not JsonValue val || !val.TryGetValue<bool>(out var flag))
            throw new RuntimeFailure("catalog_invalid", "Property must be a boolean: " + name);
        return flag;
    }

    private static string[] RequiredStringArray(JsonObject obj, string name) =>
        ToStringArray(RequiredArray(obj, name), name);

    private static string[] OptionalStringArray(JsonObject obj, string name)
    {
        if (!obj.TryGetPropertyValue(name, out var node) || node is null) return [];
        if (node is not JsonArray arr)
            throw new RuntimeFailure("catalog_invalid", "Property must be an array: " + name);
        return ToStringArray(arr, name);
    }

    private static string[] ToStringArray(JsonArray arr, string name)
    {
        var list = new List<string>(arr.Count);
        foreach (var node in arr)
        {
            if (node is not JsonValue val || !val.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text))
                throw new RuntimeFailure("catalog_invalid", $"Array '{name}' elements must be non-empty strings.");
            list.Add(text);
        }
        return list.ToArray();
    }

    private static AgentPlan? ReadAgentPlan(JsonObject bot, string botId, bool allowDotExchange)
    {
        if (!bot.TryGetPropertyValue("agent_profile", out var node) || node is null) return null;
        if (!allowDotExchange)
            throw new RuntimeFailure("catalog_invalid", $"Bot '{botId}' agent_profile requires allow_dot_exchange=true.");
        if (node is not JsonObject plan)
            throw new RuntimeFailure("catalog_invalid", $"Bot '{botId}' agent_profile must be an object.");

        AgentProfile ReadProfile(JsonNode? profileNode, string name)
        {
            if (profileNode is not JsonObject profile)
                throw new RuntimeFailure("catalog_invalid", $"Bot '{botId}' agent_profile.{name} must be an object.");
            var provider = RequiredStr(profile, "provider");
            if (provider is not ("codex" or "github-copilot"))
                throw new RuntimeFailure("catalog_invalid", $"Unsupported agent provider '{provider}' for bot '{botId}'.");
            return new AgentProfile(provider, OptionalNonEmptyString(profile, "model"), OptionalNonEmptyString(profile, "reasoning_effort"));
        }

        var primary = ReadProfile(plan["primary"], "primary");
        var secondary = plan.TryGetPropertyValue("secondary", out var secondaryNode) && secondaryNode is not null
            ? ReadProfile(secondaryNode, "secondary")
            : null;
        if (secondary?.Provider == primary.Provider)
            throw new RuntimeFailure("catalog_invalid", $"Bot '{botId}' agent_profile providers must differ.");
        return new AgentPlan(primary, secondary);
    }

    private static string? OptionalNonEmptyString(JsonObject obj, string name)
    {
        if (!obj.TryGetPropertyValue(name, out var node) || node is null) return null;
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text))
            throw new RuntimeFailure("catalog_invalid", $"Property '{name}' must be a non-empty string when specified.");
        return text;
    }
}

enum CapabilityEffect
{
    Read,
    Write,
    Reply
}

sealed record ReferenceDirectory(string RelativePath, string[] Extensions);

sealed record BotDefinition(
    string BotId,
    bool Outreach,
    bool AllowDotExchange,
    string[] Resources,
    string[] Capabilities,
    IReadOnlyDictionary<string, string> CapabilityDescriptions,
    string[] PeerBots,
    string[] ReferenceFiles,
    ReferenceDirectory[] ReferenceDirectories,
    AgentPlan? AgentPlan = null)
{
    // 追記先を固定した操作は、本人チャットを識別できるOutreachのときだけ提示・受理する。
    public string[] AllowedCapabilities(string? trigger = null) =>
        trigger == "chat" ? Capabilities : Capabilities.Where(id => id != "notion-append").ToArray();
}

sealed record ResourceDefinition(string ResourceId, string RelativePath, string[] Writers, bool MergeChatUpdates = false);

sealed record CapabilityDefinition(string CapabilityId, CapabilityEffect Effect, string[] RequiredArguments, string PromptDescription);

sealed record AgentPlan(AgentProfile Primary, AgentProfile? Secondary);

sealed record AgentProfile(string Provider, string? Model = null, string? ReasoningEffort = null);
