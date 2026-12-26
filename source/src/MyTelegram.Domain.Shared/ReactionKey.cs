namespace MyTelegram;

public static class ReactionKey
{
    public static string Normalize(string? emoji) => emoji?.Replace("\uFE0F", string.Empty) ?? string.Empty;

    public static string GetReactionKey(this IReaction reaction) => reaction switch
    {
        TReactionPaid => "paid",
        TReactionCustomEmoji custom => $"custom:{custom.DocumentId}",
        TReactionEmoji emoji => $"emoji:{Normalize(emoji.Emoticon)}",
        _ => "empty"
    };

    public static string GetReactionKey(this Reaction reaction) => reaction switch
    {
        { IsPaid: true } => "paid",
        { CustomEmojiDocumentId: long id } => $"custom:{id}",
        _ => $"emoji:{Normalize(reaction.Emoticon)}"
    };
}
