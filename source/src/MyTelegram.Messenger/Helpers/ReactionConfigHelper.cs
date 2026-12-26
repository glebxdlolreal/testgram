using MyTelegram.Messenger.Services.Impl;

namespace MyTelegram.Messenger.Helpers;

internal static class ReactionConfigHelper
{
    public const string RecentKey = "recent_reactions";
    public const int RecentLimit = 100;

    public static string? Encode(IReaction reaction) => reaction switch
    {
        TReactionEmoji { Emoticon.Length: > 0 } emoji => emoji.Emoticon,
        TReactionCustomEmoji { DocumentId: > 0 } custom => $"custom:{custom.DocumentId}",
        _ => null
    };

    public static IReaction? Decode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!value.StartsWith("custom:", StringComparison.Ordinal))
        {
            return new TReactionEmoji { Emoticon = value };
        }

        return long.TryParse(value.AsSpan(7), out var id) && id > 0
            ? new TReactionCustomEmoji { DocumentId = id }
            : null;
    }

    public static IEnumerable<IReaction> ReadRecent(string? value) =>
        (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(Decode).OfType<IReaction>().DistinctBy(SavedReactionTagAppService.GetCanonicalKey);
}
