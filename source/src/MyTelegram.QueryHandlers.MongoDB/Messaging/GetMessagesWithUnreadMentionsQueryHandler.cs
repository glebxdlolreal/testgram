using System.Linq.Expressions;
using MyTelegram.ReadModel.MongoDB;

namespace MyTelegram.QueryHandlers.MongoDB.Messaging;

public class GetMessagesWithUnreadMentionsQueryHandler(IQueryOnlyReadModelStore<MessageReadModel> store)
    : IQueryHandler<GetMessagesWithUnreadMentionsQuery, IReadOnlyCollection<IMessageReadModel>>
{
    public async Task<IReadOnlyCollection<IMessageReadModel>> ExecuteQueryAsync(
        GetMessagesWithUnreadMentionsQuery query, CancellationToken cancellationToken)
    {
        // add_offset is how the official client walks back through the mention history: it asks for
        // limit=1 at add_offset=count-1 to land on the oldest unread mention first.
        var predicate = UnreadMentionFilter.Build(query.OwnerPeerId, query.UserId, query.ToPeer,
            query.TopMsgId, query.ReadMaxId, query.ReadIds);
        return await OffsetPagination.FindAsync<MessageReadModel, MessageReadModel>(query.Offset,
            predicate, p => p.MessageId, null,
            (filter, skip, limit, ascending) => store.FindAsync(filter, skip, limit,
                new SortOptions<MessageReadModel>(p => p.MessageId, ascending ? SortType.Ascending : SortType.Descending),
                cancellationToken));
    }
}

public class GetUnreadMentionsCountQueryHandler(IQueryOnlyReadModelStore<MessageReadModel> store)
    : IQueryHandler<GetUnreadMentionsCountQuery, int>
{
    public async Task<int> ExecuteQueryAsync(GetUnreadMentionsCountQuery query, CancellationToken cancellationToken)
    {
        return (int)await store.CountAsync(
            UnreadMentionFilter.Build(query.OwnerPeerId,
                query.UserId,
                query.ToPeer,
                query.TopMsgId,
                query.ReadMaxId,
                query.ReadIds),
            cancellationToken);
    }
}

public class GetUnreadMentionIdListQueryHandler(IQueryOnlyReadModelStore<MessageReadModel> store)
    : IQueryHandler<GetUnreadMentionIdListQuery, IReadOnlyCollection<int>>
{
    public async Task<IReadOnlyCollection<int>> ExecuteQueryAsync(GetUnreadMentionIdListQuery query,
        CancellationToken cancellationToken)
    {
        return await store.FindAsync(
            UnreadMentionFilter.Build(query.OwnerPeerId,
                query.UserId,
                query.ToPeer,
                query.TopMsgId,
                query.ReadMaxId,
                query.ReadIds).And(m => m.MessageId <= query.ThroughId),
            p => p.MessageId,
            0,
            query.Limit,
            new SortOptions<MessageReadModel>(p => p.MessageId, SortType.Descending),
            cancellationToken);
    }
}

public class GetUnreadMentionCountByTopicQueryHandler(IQueryOnlyReadModelStore<MessageReadModel> store)
    : IQueryHandler<GetUnreadMentionCountByTopicQuery, IReadOnlyDictionary<int, int>>
{
    public async Task<IReadOnlyDictionary<int, int>> ExecuteQueryAsync(GetUnreadMentionCountByTopicQuery query,
        CancellationToken cancellationToken)
    {
        var filter = UnreadMentionFilter.Build(query.ChannelId, query.UserId,
            new Peer(PeerType.Channel, query.ChannelId), null, query.ReadMaxId, query.ReadIds);
        var groups = await store.GroupByAsync(filter,
            m => m.TopMsgId ?? 1,
            g => new TopicMentionCount(g.Key, g.Count()));

        return groups.ToDictionary(p => p.TopMsgId, p => p.Count);
    }

    private record TopicMentionCount(int TopMsgId, int Count);
}

internal static class UnreadMentionFilter
{
    public static Expression<Func<MessageReadModel, bool>> Build(
        long ownerPeerId,
        long userId,
        Peer toPeer,
        int? topMsgId,
        int readMaxId,
        IReadOnlyList<int> readIds)
    {
        var toPeerType = toPeer.PeerType;
        var toPeerId = toPeer.PeerId;

        return m => m.OwnerPeerId == ownerPeerId &&
                    m.ToPeerType == toPeerType &&
                    m.ToPeerId == toPeerId &&
                    m.MentionedUserIds != null &&
                    m.MentionedUserIds.Contains(userId) &&
                    m.MessageId > readMaxId &&
                    !readIds.Contains(m.MessageId) &&
                    (!topMsgId.HasValue || (m.TopMsgId ?? 1) == topMsgId);
    }
}
