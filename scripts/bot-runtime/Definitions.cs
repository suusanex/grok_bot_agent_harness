using System.Text.Json.Nodes;

namespace BotRuntime;

// 利用側カタログで宣言したBot・記憶資源・能力定義を組み合わせて許可境界を強制する。
sealed class BotCatalog
{
    internal const string ContractVersion = "issue23-runtime-1";

    internal static readonly CapabilityDefinition[] BuiltInCapabilities =
    [
        new("notion-fetch", CapabilityEffect.Read, ["target"],
            "起動元BotのNotion接続による指定ページの指定範囲読取。arguments.target は対象と範囲。結果は取得元・範囲・実際の記載（または未取得理由）として返る。"),
        new("x-fetch", CapabilityEffect.Read, ["kind"],
            "起動元Grok BotのX接続による読取専用操作。arguments.kind に \"search\"（Xの投稿検索）・\"bookmarks\"（本人のXブックマーク読取）・\"likes\"（本人のXいいね読取）のいずれかを必須指定し、\"search\" では arguments.query（クエリ・期間・対象アカウント等）、\"bookmarks\"・\"likes\" では arguments.range（件数・期間等の取得範囲）を必須指定する。結果は取得元・範囲・投稿本文・URL・発信者・日時（または利用不能）として返る。",
            EnumArguments: new Dictionary<string, string[]>(StringComparer.Ordinal) { ["kind"] = ["search", "bookmarks", "likes"] },
            ConditionalRequiredArguments:
            [
                new("kind", ["search"], ["query"]),
                new("kind", ["bookmarks", "likes"], ["range"])
            ]),
        new("notion-question", CapabilityEffect.Write, [],
            "起動元BotのNotion接続による既存質問先への本人向け質問の登録・更新。読取の代用にはせず、既存条件下で arguments に target（対象）と question（質問文）を明示する。",
            DedupArguments: ["target", "question"]),
        new("notion-append", CapabilityEffect.Write, ["body"],
            "チャットで得た共有可能な記録を起動元Botが指定済みのNotion記録先に追記する。arguments は body（追記する本文）のみ。保存先変更、既存記録の変更・削除は不可。",
            AllowedArguments: ["body"],
            AllowedTriggers: ["chat"],
            DedupArguments: ["body"]),
        new("native-reply", CapabilityEffect.Reply, ["body"],
            "起動元Botから本人への返信・通知。outcome を notify にし、arguments.body に本人へ届ける本文を書く。")
    ];

    public IReadOnlyList<ResourceDefinition> Resources { get; }
    public IReadOnlyList<BotDefinition> Bots { get; }
    public IReadOnlyList<CapabilityDefinition> Capabilities { get; }
    public bool UsesCustomCapabilities { get; }

    public BotCatalog(
        IReadOnlyList<ResourceDefinition> resources,
        IReadOnlyList<BotDefinition> bots,
        IReadOnlyList<CapabilityDefinition>? capabilities = null,
        bool usesCustomCapabilities = false)
    {
        Resources = resources;
        Bots = bots;
        Capabilities = capabilities ?? BuiltInCapabilities;
        UsesCustomCapabilities = usesCustomCapabilities;
    }

    public BotDefinition GetBot(string botId) =>
        Bots.FirstOrDefault(bot => bot.BotId == botId) ?? throw new RuntimeFailure("unknown_bot", "Bot is not registered: " + botId);

    public ResourceDefinition GetResource(string resourceId) =>
        Resources.FirstOrDefault(resource => resource.ResourceId == resourceId) ?? throw new RuntimeFailure("unknown_resource", "Resource is not registered: " + resourceId);

    public bool TryGetCapability(string capabilityId, out CapabilityDefinition? capability)
    {
        capability = Capabilities.FirstOrDefault(item => item.CapabilityId == capabilityId);
        return capability is not null;
    }

    public CapabilityDefinition GetDeclaredCapability(string capabilityId) =>
        Capabilities.FirstOrDefault(item => item.CapabilityId == capabilityId)
            ?? throw new RuntimeFailure("unknown_capability", "Capability is not registered: " + capabilityId);

    public bool IsWriteCapability(string capabilityId) =>
        Capabilities.Any(item => item.CapabilityId == capabilityId && item.Effect == CapabilityEffect.Write);

    public bool IsReplyCapability(string capabilityId) =>
        Capabilities.Any(item => item.CapabilityId == capabilityId && item.Effect == CapabilityEffect.Reply);

    public static bool IsRegisteredWrite(string capabilityId) =>
        BuiltInCapabilities.Any(item => item.CapabilityId == capabilityId && item.Effect == CapabilityEffect.Write);

    public static CapabilityDefinition GetCapability(string capabilityId) =>
        BuiltInCapabilities.FirstOrDefault(capability => capability.CapabilityId == capabilityId)
            ?? throw new RuntimeFailure("unknown_capability", "Capability is not registered: " + capabilityId);

    public string DescribeCapability(BotDefinition bot, string capabilityId) =>
        bot.CapabilityDescriptions.TryGetValue(capabilityId, out var custom) && !string.IsNullOrWhiteSpace(custom)
            ? custom
            : GetDeclaredCapability(capabilityId).PromptDescription;

    public static void ValidateArguments(CapabilityDefinition capability, JsonObject arguments)
    {
        bool HasText(string key) =>
            arguments.TryGetPropertyValue(key, out var node)
            && node is JsonValue value
            && value.TryGetValue<string>(out var text)
            && !string.IsNullOrWhiteSpace(text);

        if (capability.AllowedArguments is { Length: > 0 } allowedArgs)
        {
            foreach (var key in arguments.Select(pair => pair.Key))
            {
                if (!allowedArgs.Contains(key, StringComparer.Ordinal))
                    throw new RuntimeFailure("argument_required", $"Unexpected argument '{key}' for {capability.CapabilityId}.");
            }
        }

        foreach (var name in capability.RequiredArguments)
        {
            if (!HasText(name))
                throw new RuntimeFailure("argument_required", "Missing argument: " + capability.CapabilityId + "." + name);
        }

        if (capability.EnumArguments is not null)
        {
            foreach (var (argName, allowedValues) in capability.EnumArguments)
            {
                if (!arguments.TryGetPropertyValue(argName, out var node) || node is null)
                    continue;
                if (node is not JsonValue value || !value.TryGetValue<string>(out var actual) || !allowedValues.Contains(actual, StringComparer.Ordinal))
                    throw new RuntimeFailure("argument_required", $"Invalid argument: {capability.CapabilityId}.{argName} must be one of: {string.Join(", ", allowedValues)}");
            }
        }

        if (capability.ConditionalRequiredArguments is { Length: > 0 } conditionals)
        {
            foreach (var rule in conditionals)
            {
                if (arguments.TryGetPropertyValue(rule.Argument, out var node)
                    && node is JsonValue value
                    && value.TryGetValue<string>(out var actual)
                    && rule.Values.Contains(actual, StringComparer.Ordinal))
                {
                    foreach (var req in rule.RequiredArguments)
                    {
                        if (!HasText(req))
                            throw new RuntimeFailure("argument_required", $"Missing argument: {capability.CapabilityId}.{req}");
                    }
                }
            }
        }
    }

    public bool AllowsRegisteredFetch(BotDefinition bot, string? capabilityId)
    {
        if (string.IsNullOrWhiteSpace(capabilityId) || !bot.Capabilities.Contains(capabilityId, StringComparer.Ordinal)) return false;
        var capability = Capabilities.FirstOrDefault(item => item.CapabilityId == capabilityId);
        return capability is not null && capability.Effect == CapabilityEffect.Read;
    }

    public static bool AllowsRegisteredFetch(BotDefinition bot, string? capabilityId, BotCatalog? catalog) =>
        catalog is not null
            ? catalog.AllowsRegisteredFetch(bot, capabilityId)
            : !string.IsNullOrWhiteSpace(capabilityId)
              && bot.Capabilities.Contains(capabilityId, StringComparer.Ordinal)
              && BuiltInCapabilities.Any(item => item.CapabilityId == capabilityId && item.Effect == CapabilityEffect.Read);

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

        IReadOnlyList<CapabilityDefinition> capabilities = BuiltInCapabilities;
        var usesCustomCapabilities = false;
        if (root.TryGetPropertyValue("capabilities", out var capNode) && capNode is not null)
        {
            if (capNode is not JsonArray rawCaps || rawCaps.Count == 0)
                throw new RuntimeFailure("catalog_invalid", "Catalog capabilities must be a non-empty array.");
            var declared = new List<CapabilityDefinition>(rawCaps.Count);
            var capIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in rawCaps)
            {
                var item = node as JsonObject ?? throw new RuntimeFailure("catalog_invalid", "Catalog capability entry must be an object.");
                var capId = RequiredToken(item, "capability_id");
                if (!capIds.Add(capId))
                    throw new RuntimeFailure("catalog_invalid", "Duplicate capability_id: " + capId);
                var effectRaw = RequiredStr(item, "effect");
                var effect = effectRaw switch
                {
                    "read" => CapabilityEffect.Read,
                    "write" => CapabilityEffect.Write,
                    "reply" => CapabilityEffect.Reply,
                    _ => throw new RuntimeFailure("catalog_invalid", $"Capability '{capId}' has invalid effect '{effectRaw}'. Expected read, write, or reply.")
                };
                var description = RequiredStr(item, "description");
                var requiredArgs = OptionalStringArray(item, "required_arguments");
                var allowedArgs = item.TryGetPropertyValue("allowed_arguments", out var allowedNode) && allowedNode is not null
                    ? ToNonEmptyStringArray(allowedNode, "allowed_arguments")
                    : null;
                IReadOnlyDictionary<string, string[]>? enumArgs = null;
                if (item.TryGetPropertyValue("enum_arguments", out var enumNode) && enumNode is not null)
                {
                    if (enumNode is not JsonObject enumObj)
                        throw new RuntimeFailure("catalog_invalid", $"Capability '{capId}' enum_arguments must be an object.");
                    var dict = new Dictionary<string, string[]>(StringComparer.Ordinal);
                    foreach (var pair in enumObj)
                    {
                        var values = ToNonEmptyStringArray(pair.Value, $"enum_arguments.{pair.Key}");
                        if (values.Length == 0)
                            throw new RuntimeFailure("catalog_invalid", $"Capability '{capId}' enum_arguments.{pair.Key} must not be empty.");
                        dict[pair.Key] = values;
                    }
                    enumArgs = dict;
                }
                ConditionalRequiredArgument[]? conditionalRules = null;
                if (item.TryGetPropertyValue("conditional_required_arguments", out var condNode) && condNode is not null)
                {
                    if (condNode is not JsonArray condArr)
                        throw new RuntimeFailure("catalog_invalid", $"Capability '{capId}' conditional_required_arguments must be an array.");
                    var rules = new List<ConditionalRequiredArgument>(condArr.Count);
                    foreach (var cItem in condArr)
                    {
                        var cObj = cItem as JsonObject ?? throw new RuntimeFailure("catalog_invalid", $"Capability '{capId}' conditional_required_arguments entry must be an object.");
                        var argName = RequiredStr(cObj, "argument");
                        var values = RequiredStringArray(cObj, "values");
                        var reqs = RequiredStringArray(cObj, "required_arguments");
                        if (values.Length == 0 || reqs.Length == 0)
                            throw new RuntimeFailure("catalog_invalid", $"Capability '{capId}' conditional_required_arguments entries require non-empty values and required_arguments.");
                        rules.Add(new ConditionalRequiredArgument(argName, values, reqs));
                    }
                    conditionalRules = rules.ToArray();
                }
                var allowedTriggers = item.TryGetPropertyValue("allowed_triggers", out var trigNode) && trigNode is not null
                    ? ToNonEmptyStringArray(trigNode, "allowed_triggers")
                    : null;
                var dedupArgs = item.TryGetPropertyValue("dedup_arguments", out var dedupNode) && dedupNode is not null
                    ? ToNonEmptyStringArray(dedupNode, "dedup_arguments")
                    : null;

                declared.Add(new CapabilityDefinition(
                    capId,
                    effect,
                    requiredArgs,
                    description,
                    allowedArgs,
                    enumArgs,
                    conditionalRules,
                    allowedTriggers,
                    dedupArgs));
            }
            capabilities = declared.ToArray();
            usesCustomCapabilities = true;
        }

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
                if (capabilities.All(declared => declared.CapabilityId != c))
                    throw new RuntimeFailure("catalog_invalid", $"Bot '{botId}' references unknown capability '{c}'.");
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

            bots.Add(new BotDefinition(
                botId,
                outreach,
                allowDotExchange,
                botResources,
                botCapabilities,
                descriptions,
                peerBots,
                refFiles,
                refDirs.ToArray()));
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

        return new BotCatalog(resources.ToArray(), bots.ToArray(), capabilities, usesCustomCapabilities);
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

    private static string[] ToNonEmptyStringArray(JsonNode? node, string name)
    {
        if (node is not JsonArray arr)
            throw new RuntimeFailure("catalog_invalid", $"Property '{name}' must be an array.");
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
}

enum CapabilityEffect
{
    Read,
    Write,
    Reply
}

sealed record ConditionalRequiredArgument(string Argument, string[] Values, string[] RequiredArguments);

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
    ReferenceDirectory[] ReferenceDirectories)
{
    public string[] AllowedCapabilities(string? trigger = null) =>
        trigger == "chat" ? Capabilities : Capabilities.Where(id => id != "notion-append").ToArray();

    public string[] AllowedCapabilities(BotCatalog catalog, string? trigger = null) =>
        Capabilities.Where(id =>
        {
            if (!catalog.TryGetCapability(id, out var cap) || cap is null) return false;
            if (cap.AllowedTriggers is null) return true;
            if (string.IsNullOrWhiteSpace(trigger)) return false;
            return cap.AllowedTriggers.Contains(trigger, StringComparer.Ordinal);
        }).ToArray();
}

sealed record ResourceDefinition(string ResourceId, string RelativePath, string[] Writers, bool MergeChatUpdates = false);

sealed record CapabilityDefinition(
    string CapabilityId,
    CapabilityEffect Effect,
    string[] RequiredArguments,
    string PromptDescription,
    string[]? AllowedArguments = null,
    IReadOnlyDictionary<string, string[]>? EnumArguments = null,
    ConditionalRequiredArgument[]? ConditionalRequiredArguments = null,
    string[]? AllowedTriggers = null,
    string[]? DedupArguments = null);
