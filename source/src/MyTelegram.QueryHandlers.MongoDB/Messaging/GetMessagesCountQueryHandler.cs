using MyTelegram.ReadModel.MongoDB;

namespace MyTelegram.QueryHandlers.MongoDB.Messaging;

// ReSharper disable once UnusedMember.Global
public class GetMessagesCountQueryHandler(
    IQueryOnlyReadModelStore<MessageReadModel> store,
    IQueryOnlyReadModelStore<MessageTokenReadModel> messageTokenStore,
    IMongoDatabase database,
    MyTelegram.Domain.Shared.IMessageEncryptionHelper encryption)
    : IQueryHandler<GetMessagesCountQuery, int>
{
    public async Task<int> ExecuteQueryAsync(GetMessagesCountQuery query, CancellationToken cancellationToken)
    {
        var messagesQuery = query.Query.SearchMode == MessageSearchMode.Text
            ? query.Query : query.Query with { OffsetRate = 0 };
        if (messagesQuery.Tokens?.Count > 0 && messagesQuery.FilterSenderChannelId <= 0)
        {
            var tokenPredicate = GetMessagesQueryHandler.BuildTokenBasePredicate(messagesQuery);
            if (messagesQuery.Offset != null)
            {
                tokenPredicate = OffsetPagination.ApplyFilters(tokenPredicate, messagesQuery.Offset, p => p.MessageId, p => p.Date);
            }

            if (query.GreaterThanMessageId > 0)
            {
                tokenPredicate = tokenPredicate.And(p => p.MessageId > query.GreaterThanMessageId);
            }

            return (int)await messageTokenStore.CountAsync(tokenPredicate, cancellationToken);
        }

        var predicate = GetMessagesQueryHandler.BuildBasePredicate(messagesQuery);
        if (messagesQuery.Offset != null)
        {
            predicate = OffsetPagination.ApplyFilters(predicate, messagesQuery.Offset, p => p.MessageId, p => p.Date);
        }

        if (query.GreaterThanMessageId > 0)
        {
            predicate = predicate.And(p => p.MessageId > query.GreaterThanMessageId);
        }

        if (messagesQuery.SearchMode != MessageSearchMode.Text)
        {
            return await MessageSearchPipeline.ReadAsync(database, encryption, messagesQuery, predicate, cancellationToken);
        }

        return (int)await store.CountAsync(predicate, cancellationToken);
    }
}
