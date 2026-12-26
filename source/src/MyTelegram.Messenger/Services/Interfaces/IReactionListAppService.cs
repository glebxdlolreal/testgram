namespace MyTelegram.Messenger.Services.Interfaces;

/// <summary>
/// Reads the server's catalogue of available reactions (the "reactions" collection, seeded by
/// scripts/seed_reactions.py) so the various reaction list methods share one source of truth.
/// See https://corefork.telegram.org/api/reactions
/// </summary>
public interface IReactionListAppService
{
    /// <summary>
    /// Active, non-Premium emoji reactions in display order.
    /// </summary>
    Task<List<IReaction>> GetActiveEmojiReactionsAsync(int limit);

    Task ValidateEmoticonsAsync(IEnumerable<string> emoticons, bool isPremium = true);

    Task<bool> AreCustomEmojiAsync(IEnumerable<long> documentIds);
}
