namespace MyTelegram.Messenger.Services.Interfaces;

/// <summary>
/// Manages Saved Messages subdialogs (<c>parent_peer == null</c>), their pinned order, history
/// pagination, deletion batching, and hash computation.
/// See https://corefork.telegram.org/api/saved-messages
/// </summary>
public interface ISavedDialogAppService
{
    Task<List<Peer>> GetPinnedPeersAsync(long userId);

    Task<bool> HasSavedDialogAsync(long userId, Peer savedPeer);

    Task SetPinnedPeerAsync(long userId, Peer savedPeer, bool pinned, int maxPinnedLimit);

    Task<List<Peer>> ReorderPinnedPeersAsync(long userId, IReadOnlyList<Peer> order, bool force, int maxPinnedLimit);

    /// <summary>
    /// Removes any pinned saved dialogs that no longer have messages and returns the peers that were unpinned.
    /// </summary>
    Task<List<Peer>> PruneEmptyPinnedPeersAsync(long userId);

    Task<SavedDialogsPageResult> GetSavedDialogsPageAsync(
        long userId,
        bool excludePinned,
        int offsetDate,
        int offsetId,
        Peer? offsetPeer,
        int limit);

    Task<List<SavedDialogSummary>> GetSavedDialogsByPeersAsync(long userId, IReadOnlyList<Peer> peers);

    Task<List<SavedDialogSummary>> GetPinnedSavedDialogsAsync(long userId);

    Task<SavedHistoryPageResult> GetSavedHistoryAsync(
        long userId,
        Peer savedPeer,
        int offsetId,
        int offsetDate,
        int addOffset,
        int limit,
        int maxId,
        int minId);

    Task<SavedHistoryDeleteBatch> GetSavedMessagesForDeleteAsync(
        long userId,
        Peer savedPeer,
        int maxId,
        int minDate,
        int maxDate,
        int pageSize);

    long ComputeSavedDialogsHash(IReadOnlyList<SavedDialogSummary> dialogs);
}

public sealed record SavedDialogSummary(
    Peer Peer,
    bool Pinned,
    int TopMessageId,
    int Date,
    int? EditDate);

public sealed record SavedDialogsPageResult(
    List<SavedDialogSummary> Dialogs,
    int TotalCount,
    bool HasMore);

public sealed record SavedHistoryPageResult(
    List<int> MessageIds,
    int TotalCount,
    bool HasMore);

public sealed record SavedHistoryDeleteBatch(
    List<MessageItemToBeDeleted> Items,
    bool HasMore,
    int NewTopMessageId,
    bool HasReactionTags);
