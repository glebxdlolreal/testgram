namespace MyTelegram.QueryHandlers.InMemory.Updates;

public class GetChannelUpdatesByGlobalSeqNoQueryHandler(IQueryOnlyReadModelStore<UpdatesReadModel> store) :
    IQueryHandler<GetChannelUpdatesByGlobalSeqNoQuery,
        IReadOnlyCollection<IUpdatesReadModel>>
{
    public async Task<IReadOnlyCollection<IUpdatesReadModel>> ExecuteQueryAsync(GetChannelUpdatesByGlobalSeqNoQuery query, CancellationToken cancellationToken)
    {
        return await store.FindAsync(p =>
            query.ChannelIdList.Contains(p.OwnerPeerId) &&
            p.GlobalSeqNo > query.MinGlobalSeqNo &&
            (p.OnlySendToThisAuthKeyId == null || p.OnlySendToThisAuthKeyId == query.PermAuthKeyId) &&
            (p.ExcludeAuthKeyId == null || p.ExcludeAuthKeyId != query.PermAuthKeyId) &&
            (p.OnlySendToUserId == null || p.OnlySendToUserId == query.SelfUserId) &&
            (p.ExcludeUserId == null || p.ExcludeUserId != query.SelfUserId),
            0,
            query.Limit,
            sort: new SortOptions<UpdatesReadModel>(p => p.GlobalSeqNo, SortType.Ascending),
            cancellationToken: cancellationToken);
    }
}