using System.Linq.Expressions;

namespace MyTelegram.QueryHandlers.InMemory.Messaging;

public class
    GetMessageIdListByChannelIdQueryHandler(IQueryOnlyReadModelStore<MessageReadModel> store) : IQueryHandler<GetMessageIdListByChannelIdQuery, IReadOnlyCollection<int>>
{
    public async Task<IReadOnlyCollection<int>> ExecuteQueryAsync(GetMessageIdListByChannelIdQuery query,
        CancellationToken cancellationToken)
    {
        Expression<Func<MessageReadModel, bool>> predicate = query.MaxId > 0
            ? p => p.OwnerPeerId == query.ChannelId && p.MessageId <= query.MaxId
            : p => p.OwnerPeerId == query.ChannelId;

        return await store.FindAsync(predicate,
                p => p.MessageId,
                limit: query.Limit,
                sort: new SortOptions<MessageReadModel>(p => p.MessageId, SortType.Descending),
                cancellationToken: cancellationToken);
    }
}