using System.Text.Json;

namespace MyTelegram.Messenger.Services.Ai;

internal static class AiToneCatalog
{
    // Only these built-ins are global. The provider's source tag alone does not imply visibility.
    private static readonly string[] Builtins = ["formal", "short", "tribal", "corp", "biblical", "viking", "zen", "markupper", "voice"];
    internal const long DefaultIcon = 5152120481972748289L;

    internal static IReadOnlyList<TAiComposeToneDefault> Read(JsonElement styles)
    {
        var tones = new List<TAiComposeToneDefault>();
        foreach (var name in Builtins)
        {
            if (!styles.TryGetProperty(name, out var value) || value.GetProperty("source").GetString() != "telegram") continue;
            var title = value.GetProperty("name").GetString();
            if (string.IsNullOrWhiteSpace(title) || !long.TryParse(value.GetProperty("emoji_id").ToString(), out var id) || id <= 0)
                throw new JsonException("Invalid catalogue entry");
            tones.Add(new TAiComposeToneDefault { Tone = name, Title = title, EmojiId = id });
        }
        return tones;
    }
}
