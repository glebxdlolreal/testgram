namespace MyTelegram.QueryHandlers.InMemory.Messaging;

public class GetMessagesCountQueryHandler(IQueryOnlyReadModelStore<MessageReadModel> store)
    : IQueryHandler<GetMessagesCountQuery, MessageCountResult>
{
    public async Task<MessageCountResult> ExecuteQueryAsync(GetMessagesCountQuery request, CancellationToken cancellationToken)
    {
        var query = request.Query;
        var basePredicate = GetMessagesQueryHandler.BuildBasePredicate(query);
        var total = (int)await store.CountAsync(basePredicate, cancellationToken);
        var offsetIdOffset = 0;
        if (query.OffsetDate > 0)
        {
            offsetIdOffset = (int)await store.CountAsync(
                basePredicate.And(p => p.Date > query.OffsetDate),
                cancellationToken);
        }
        else if (query.Offset?.OffsetId > 0)
        {
            var offsetId = query.Offset.OffsetId;
            offsetIdOffset = (int)await store.CountAsync(
                basePredicate.And(p => p.MessageId >= offsetId),
                cancellationToken);
        }

        return new MessageCountResult(total, offsetIdOffset);
    }
}
