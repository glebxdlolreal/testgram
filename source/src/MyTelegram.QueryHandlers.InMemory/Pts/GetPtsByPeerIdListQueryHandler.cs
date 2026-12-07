namespace MyTelegram.QueryHandlers.InMemory.Pts;

public class GetPtsByPeerIdListQueryHandler(IQueryOnlyReadModelStore<PtsReadModel> store)
    : IQueryHandler<GetPtsByPeerIdListQuery, IReadOnlyCollection<IPtsReadModel>>
{
    public async Task<IReadOnlyCollection<IPtsReadModel>> ExecuteQueryAsync(
        GetPtsByPeerIdListQuery query,
        CancellationToken cancellationToken)
    {
        if (query.PeerIds.Count == 0)
        {
            return [];
        }

        return await store.FindAsync(p => query.PeerIds.Contains(p.PeerId), cancellationToken: cancellationToken);
    }
}
