namespace MyTelegram.QueryHandlers.InMemory.Messaging;

public class GetTopMessageIdQueryHandler(IQueryOnlyReadModelStore<MessageReadModel> store) : IQueryHandler<GetTopMessageIdQuery, int>
{
    public Task<int> ExecuteQueryAsync(GetTopMessageIdQuery query, CancellationToken cancellationToken)
    {
        if (query.ToPeerId.HasValue)
        {
            var toPeerId = query.ToPeerId.Value;
            return store.FirstOrDefaultAsync(
                p => p.OwnerPeerId == query.OwnerPeerId && p.ToPeerId == toPeerId && !p.IsQuickReplyMessage && !query.MessageIds.Contains(p.MessageId), p => p.MessageId,
                new SortOptions<MessageReadModel>(p => p.MessageId, SortType.Descending), cancellationToken);
        }

        return store.FirstOrDefaultAsync(
            p => p.OwnerPeerId == query.OwnerPeerId && !p.IsQuickReplyMessage && !query.MessageIds.Contains(p.MessageId), p => p.MessageId,
            new SortOptions<MessageReadModel>(p => p.MessageId, SortType.Descending), cancellationToken);
    }
}