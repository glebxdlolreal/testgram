namespace MyTelegram.QueryHandlers.InMemory.Messaging;

// ReSharper disable once UnusedMember.Global
public class GetMessagesCountQueryHandler(IQueryOnlyReadModelStore<MessageReadModel> store)
    : IQueryHandler<GetMessagesCountQuery, int>
{
    public async Task<int> ExecuteQueryAsync(GetMessagesCountQuery query, CancellationToken cancellationToken)
    {
        var messagesQuery = query.Query with { OffsetRate = 0 };
        var predicate = GetMessagesQueryHandler.BuildBasePredicate(messagesQuery);
        if (messagesQuery.Offset != null)
        {
            predicate = OffsetPagination.ApplyFilters(predicate, messagesQuery.Offset, p => p.MessageId, p => p.Date);
        }

        if (query.GreaterThanMessageId > 0)
        {
            predicate = predicate.And(p => p.MessageId > query.GreaterThanMessageId);
        }

        return (int)await store.CountAsync(predicate, cancellationToken);
    }
}
