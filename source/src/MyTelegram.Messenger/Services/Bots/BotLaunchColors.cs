using System.Globalization;
using MongoDB.Bson;

namespace MyTelegram.Messenger.Services.Bots;

/// <summary>Light and dark launch colors in the order submitted by the BotFather Mini App.</summary>
internal static class BotLaunchColors
{
    private static readonly string[] Fields = ["bg_color", "bg_dark_color", "header_color", "header_dark_color"];

    internal static bool TryParse(string value, out BsonDocument result)
    {
        result = new();
        var values = value.Split(',');
        if (values.Length != Fields.Length) return false;
        for (var index = 0; index < Fields.Length; index++)
        {
            var color = values[index];
            if (color == "") continue;
            if (color.Length != 7 || color[0] != '#' || !color.Skip(1).All(char.IsAsciiHexDigit)) return false;
            result[Fields[index]] = int.Parse(color.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }
        return true;
    }

    private static int? ReadColor(BsonDocument? info, string key)
    {
        if (info?.GetValue("LaunchColors", BsonNull.Value) is not BsonDocument colors ||
            !colors.TryGetValue(key, out var color) || !color.IsNumeric || color.ToDouble() is < 0 or > 0xffffff) return null;
        return color.ToInt32();
    }

    internal static Dictionary<string, string> Read(BsonDocument? info) =>
        Fields.ToDictionary(field => field, field => ReadColor(info, field) is int color ? $"#{color:x6}" : "");

    internal static byte[]? ReadIcon(BsonDocument? info) =>
        info?.GetValue("LaunchIcon", BsonNull.Value) is BsonBinaryData data ? data.Bytes : null;

    internal static TBotAppSettings? ToAppSettings(BsonDocument info)
    {
        var settings = new TBotAppSettings
        {
            BackgroundColor = ReadColor(info, "bg_color"),
            BackgroundDarkColor = ReadColor(info, "bg_dark_color"),
            HeaderColor = ReadColor(info, "header_color"),
            HeaderDarkColor = ReadColor(info, "header_dark_color")
        };
        if (ReadIcon(info) is { Length: > 0 } icon) settings.PlaceholderPath = icon;
        return settings.CalculateFlags() != 0 ? settings : null;
    }
}
