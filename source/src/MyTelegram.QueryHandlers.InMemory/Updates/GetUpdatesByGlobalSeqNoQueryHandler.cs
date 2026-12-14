namespace MyTelegram.QueryHandlers.InMemory.Updates;

public class GetUpdatesByGlobalSeqNoQueryHandler(IQueryOnlyReadModelStore<UpdatesReadModel> store)
    : IQueryHandler<GetUpdatesByGlobalSeqNoQuery, IReadOnlyCollection<IUpdatesReadModel>>
{
    public async Task<IReadOnlyCollection<IUpdatesReadModel>> ExecuteQueryAsync(GetUpdatesByGlobalSeqNoQuery query, CancellationToken cancellationToken)
    {
        return await store.FindAsync(p => p.OwnerPeerId == query.UserId &&
            (p.OnlySendToUserId == null || p.OnlySendToUserId == query.UserId) &&
            (p.ExcludeUserId == null || p.ExcludeUserId != query.UserId) &&
            (p.OnlySendToThisAuthKeyId == null || p.OnlySendToThisAuthKeyId == query.PermAuthKeyId) &&
            (p.ExcludeAuthKeyId == null || p.ExcludeAuthKeyId != query.PermAuthKeyId) &&
            ((query.BotOnly != true && p.GlobalSeqNo > query.MinGlobalSeqNo &&
              (p.UpdatesType == UpdatesType.EncryptedUpdates ||
               (p.UpdatesType == UpdatesType.Updates && p.Pts == 0) ||
               (p.UpdatesType == UpdatesType.BotQtsUpdates && p.MessageId == null))) ||
             (query.BotOnly != false && p.UpdatesType == UpdatesType.BotQtsUpdates && p.MessageId > query.MinQts)),
            0, query.Limit,
            sort: query.BotOnly == true
                ? new SortOptions<UpdatesReadModel>(p => p.MessageId, SortType.Ascending)
                : new SortOptions<UpdatesReadModel>(p => p.GlobalSeqNo, SortType.Ascending),
            cancellationToken: cancellationToken);
    }
}
