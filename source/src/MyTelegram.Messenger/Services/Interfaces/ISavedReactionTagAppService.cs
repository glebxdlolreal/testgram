namespace MyTelegram.Messenger.Services.Interfaces;

/// <summary>
/// Stores user-defined titles and computes authoritative counts/hashes for
/// <a href="https://corefork.telegram.org/api/saved-messages#tags">saved message tags</a>.
/// </summary>
public interface ISavedReactionTagAppService
{
    /// <summary>
    /// Returns saved message tags for <paramref name="userId"/>, optionally scoped to a specific
    /// saved subdialog <paramref name="savedPeer"/>. Sorted by <c>Count DESC</c>, then unsigned
    /// <c>TagHash DESC</c> per Telegram / TDLib specification.
    /// When <paramref name="savedPeer"/> is non-null, only tags with <c>Count &gt; 0</c> are returned
    /// and <c>Title</c> is omitted (<c>null</c>) to match client hash expectations.
    /// </summary>
    Task<List<SavedReactionTagItem>> GetTagsAsync(long userId, Peer? savedPeer = null);

    /// <summary>
    /// Sets (or clears, when <paramref name="title"/> is null/empty) the title of a single tag.
    /// </summary>
    Task SetTitleAsync(long userId, IReaction reaction, string? title);

    /// <summary>
    /// Computes the 64-bit <c>messages.getSavedReactionTags</c> hash matching the official spec and TDLib.
    /// </summary>
    long ComputeTagsHash(IReadOnlyList<SavedReactionTagItem> tags);

    /// <summary>
    /// Computes the 64-bit <c>messages.getDefaultTagReactions</c> hash matching TDLib's
    /// <c>get_reaction_types_hash</c>.
    /// </summary>
    long ComputeDefaultTagReactionsHash(IReadOnlyList<IReaction> reactions);
}

/// <summary>
/// A single saved message tag: the reaction itself, its optional user-defined title, and how many
/// Saved Messages currently carry it.
/// </summary>
public sealed record SavedReactionTagItem(IReaction Reaction, string? Title, int Count);
