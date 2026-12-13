using System.Text.Json;

namespace MyTelegram.Messenger.Services.Ai;

internal static class AiToneCatalog
{
    // The Telegram client catalogue has this order. /api/styles is an alphabetically keyed map.
    private static readonly string[] Order = ["formal", "short", "tribal", "corp", "biblical", "viking", "zen", "markupper", "voice"];
    internal const long DefaultIcon = 5152120481972748289L;

    internal static IReadOnlyList<TAiComposeToneDefault> Read(JsonElement styles)
    {
        var tones = new Dictionary<string, TAiComposeToneDefault>(StringComparer.Ordinal);
        foreach (var entry in styles.EnumerateObject())
        {
            var value = entry.Value;
            if (value.GetProperty("source").GetString() != "telegram") continue;
            var title = value.GetProperty("name").GetString();
            if (string.IsNullOrWhiteSpace(title) || !long.TryParse(value.GetProperty("emoji_id").ToString(), out var id) || id <= 0)
                throw new JsonException("Invalid catalogue entry");
            tones.Add(entry.Name, new TAiComposeToneDefault { Tone = entry.Name, Title = title, EmojiId = id });
        }
        return Order.Where(tones.ContainsKey).Concat(tones.Keys.Except(Order).Order(StringComparer.Ordinal)).Select(name => tones[name]).ToList();
    }
}
