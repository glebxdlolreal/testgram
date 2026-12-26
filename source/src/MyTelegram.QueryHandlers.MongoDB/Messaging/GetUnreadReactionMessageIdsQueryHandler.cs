namespace MyTelegram.QueryHandlers.MongoDB.Messaging;

public class GetUnreadReactionMessageIdsQueryHandler(IQueryOnlyReadModelStore<MessageReadModel> store)
    : IQueryHandler<GetUnreadReactionMessageIdsQuery, IReadOnlyCollection<int>>
{
    public Task<IReadOnlyCollection<int>> ExecuteQueryAsync(
        GetUnreadReactionMessageIdsQuery query, CancellationToken cancellationToken)
    {
        return store.FindAsync(
            m => m.OwnerPeerId == query.OwnerPeerId && m.ToPeerType == query.Peer.PeerType &&
                 m.ToPeerId == query.Peer.PeerId && m.SenderUserId == query.UserId &&
                 m.RecentReactions2 != null &&
                 m.RecentReactions2.Any(r => r.SenderUserId != query.UserId && r.Date > query.PreviousDate) &&
                 !m.RecentReactions2.Any(r => r.SenderUserId != query.UserId && r.Date > query.ReadAt) &&
                 (!query.TopMsgId.HasValue || m.TopMsgId == query.TopMsgId) &&
                 (query.SavedPeer == null || m.SavedPeerId != null &&
                  m.SavedPeerId.PeerType == query.SavedPeer.PeerType && m.SavedPeerId.PeerId == query.SavedPeer.PeerId),
            m => m.MessageId, cancellationToken: cancellationToken);
    }
}
