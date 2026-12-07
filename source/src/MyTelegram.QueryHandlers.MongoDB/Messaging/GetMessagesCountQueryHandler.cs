using MyTelegram.ReadModel.MongoDB;

namespace MyTelegram.QueryHandlers.MongoDB.Messaging;

public class GetMessagesCountQueryHandler(
    IQueryOnlyReadModelStore<MessageReadModel> store,
    IQueryOnlyReadModelStore<MessageTokenReadModel> messageTokenStore)
    : IQueryHandler<GetMessagesCountQuery, MessageCountResult>
{
    public async Task<MessageCountResult> ExecuteQueryAsync(GetMessagesCountQuery request, CancellationToken cancellationToken)
    {
        var query = request.Query;
        if (query.Tokens?.Count > 0 && query.FilterSenderChannelId <= 0)
        {
            var tokenBase = GetMessagesQueryHandler.BuildTokenBasePredicate(query);
            var tokenTotal = (int)await messageTokenStore.CountAsync(tokenBase, cancellationToken);
            var tokenOffset = 0;
            if (query.OffsetDate > 0)
            {
                tokenOffset = (int)await messageTokenStore.CountAsync(
                    tokenBase.And(p => p.Date > query.OffsetDate),
                    cancellationToken);
            }
            else if (query.Offset?.OffsetId > 0)
            {
                var offsetId = query.Offset.OffsetId;
                tokenOffset = (int)await messageTokenStore.CountAsync(
                    tokenBase.And(p => p.MessageId >= offsetId),
                    cancellationToken);
            }

            return new MessageCountResult(tokenTotal, tokenOffset);
        }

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
