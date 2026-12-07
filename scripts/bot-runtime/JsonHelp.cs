using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BotRuntime;

static class JsonHelp
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static JsonObject ParseObject(string json)
    {
        var node = JsonNode.Parse(json) ?? throw new RuntimeFailure("json", "JSON value is missing.");
        return node as JsonObject ?? throw new RuntimeFailure("json", "JSON value must be an object.");
    }

    public static string Write(JsonObject value) => value.ToJsonString(Indented) + Environment.NewLine;

    public static string RequiredString(JsonObject source, string name)
    {
        if (!source.TryGetPropertyValue(name, out var node) || node is not JsonValue value || !value.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text))
            throw new RuntimeFailure("json", "Missing string property: " + name);
        return text;
    }

    public static string? OptionalString(JsonObject source, string name)
    {
        if (!source.TryGetPropertyValue(name, out var node) || node is null) return null;
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text))
            throw new RuntimeFailure("json", "Property must be a string: " + name);
        return text;
    }

    public static JsonArray RequiredArray(JsonObject source, string name)
    {
        if (!source.TryGetPropertyValue(name, out var node) || node is not JsonArray array)
            throw new RuntimeFailure("json", "Missing array property: " + name);
        return array;
    }

    public static JsonObject RequiredObject(JsonObject source, string name)
    {
        if (!source.TryGetPropertyValue(name, out var node) || node is not JsonObject value)
            throw new RuntimeFailure("json", "Missing object property: " + name);
        return value;
    }

    public static JsonObject CloneObject(JsonObject source) => ParseObject(source.ToJsonString());

    public static string Canonical(JsonNode node) => node.ToJsonString();
}

static class Hashing
{
    public static string Sha256(string text) => Sha256(new UTF8Encoding(false).GetBytes(text));

    public static string Sha256(byte[] data) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant();

    public static string Short(string material) => Sha256(material)[..16];
}

sealed class RuntimeFailure : Exception
{
    public RuntimeFailure(string code, string message) : base(code + ": " + message)
    {
        Code = code;
    }

    public string Code { get; }
}
