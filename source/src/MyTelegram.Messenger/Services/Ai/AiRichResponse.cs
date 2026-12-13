using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace MyTelegram.Messenger.Services.Ai;

internal static class AiRichResponse
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    public static TRichMessage Read(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("blocks", out var blocks)
            || blocks.ValueKind != JsonValueKind.Array || blocks.GetArrayLength() == 0)
            throw new JsonException("Missing rich message blocks");
        var nodes = 0;
        var result = new TRichMessage { Blocks = [], Photos = [], Documents = [],
            Rtl = element.TryGetProperty("rtl", out var rtl) && rtl.ValueKind == JsonValueKind.True };
        foreach (var block in blocks.EnumerateArray())
        {
            var node = Normalize(block, typeof(IPageBlock), 0, ref nodes);
            result.Blocks.Add(node!.Deserialize<IPageBlock>(Options) ?? throw new JsonException("Missing page block"));
        }
        // Forces validation of required TL fields before a malformed provider result is cached or billed.
        result.ToBytes();
        return result;
    }

    private static JsonNode? Normalize(JsonElement value, Type target, int depth, ref int nodes)
    {
        if (depth > 40 || ++nodes > 12000) throw new JsonException("Rich message exceeds nesting or size limits");
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (target.IsGenericType && target.GetGenericTypeDefinition() == typeof(TVector<>))
        {
            var array = new JsonArray();
            foreach (var child in value.EnumerateArray())
                array.Add(Normalize(child, target.GenericTypeArguments[0], depth + 1, ref nodes));
            return array;
        }
        if (!typeof(IObject).IsAssignableFrom(target)) return JsonNode.Parse(value.GetRawText());
        // sosun stringifies nested TL objects at deeper levels. Only unwrap a string where the
        // schema expects an object, so a literal JSON example in a user's text remains literal.
        if (value.ValueKind == JsonValueKind.String)
        {
            using var inner = JsonDocument.Parse(value.GetString()!);
            return Normalize(inner.RootElement, target, depth + 1, ref nodes);
        }
        var name = "T" + value.GetProperty("_").GetString()!.Split('.').Last();
        var type = target.GetCustomAttributes<JsonDerivedTypeAttribute>().FirstOrDefault(a => a.DerivedType.Name == name)?.DerivedType
            ?? throw new JsonException("Unknown rich message constructor");
        var result = new JsonObject { ["$type"] = name };
        foreach (var field in type.GetProperties().Where(p => p.CanWrite && p.Name is not "Flags" and not "Flags2"))
        {
            var key = JsonNamingPolicy.SnakeCaseLower.ConvertName(field.Name);
            if (value.TryGetProperty(key, out var member))
                result[key] = Normalize(member, field.PropertyType, depth + 1, ref nodes);
        }
        return result;
    }
}
