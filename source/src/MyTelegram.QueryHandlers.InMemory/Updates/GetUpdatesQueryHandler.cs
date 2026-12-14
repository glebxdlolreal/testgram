namespace MyTelegram.QueryHandlers.InMemory.Updates;

public class GetUpdatesQueryHandler(IQueryOnlyReadModelStore<UpdatesReadModel> store) : IQueryHandler<GetUpdatesQuery, IReadOnlyCollection<IUpdatesReadModel>>
{
    public async Task<IReadOnlyCollection<IUpdatesReadModel>> ExecuteQueryAsync(GetUpdatesQuery query,
        CancellationToken cancellationToken)
    {
        Expression<Func<UpdatesReadModel, bool>> predicate = p => p.OwnerPeerId == query.PeerId &&
            p.Pts > query.MinPts &&
            (p.OnlySendToUserId == null || p.OnlySendToUserId == query.SelfUserId) &&
            (p.ExcludeUserId == null || p.ExcludeUserId != query.SelfUserId) &&
            (p.OnlySendToThisAuthKeyId == null || p.OnlySendToThisAuthKeyId == query.PermAuthKeyId);
        // Live sender exclusion cannot acknowledge a positive PTS. The RPC may be lost.
        return await store.FindAsync(predicate,
            0,
            query.Limit,
            sort: new SortOptions<UpdatesReadModel>(p => p.Pts, SortType.Ascending),
            cancellationToken: cancellationToken);
    }
}