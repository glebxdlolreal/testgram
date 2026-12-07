namespace MyTelegram.QueryHandlers.InMemory.Dialog;

public class GetDialogsQueryHandler(IQueryOnlyReadModelStore<DialogReadModel> store)
    : IQueryHandler<GetDialogsQuery, IReadOnlyCollection<IDialogReadModel>>
{
    public async Task<IReadOnlyCollection<IDialogReadModel>> ExecuteQueryAsync(GetDialogsQuery query,
        CancellationToken cancellationToken)
    {
        var needPinnedParameter = false;
        var pinned = false;
        if (query.Pinned.HasValue)
        {
            needPinnedParameter = true;
            pinned = query.Pinned.Value;
        }

        Expression<Func<DialogReadModel, bool>> predicate = x => x.OwnerId == query.OwnerId && !x.IsDeleted;
        if (!query.IncludeAllFolders || query.FolderId.HasValue)
        {
            var mainList = !query.FolderId.HasValue || query.FolderId == 0;
            predicate = predicate
                .WhereIf(mainList, p => p.FolderId == null || p.FolderId == 0)
                .WhereIf(!mainList, p => p.FolderId == query.FolderId);
        }

        predicate = predicate
            .WhereIf(needPinnedParameter, p => p.Pinned == pinned)
            .WhereIf(query.PeerIdList?.Count > 0, p => query.PeerIdList!.Contains(p.ToPeerId));

        var sort = new SortOptions<DialogReadModel>(p => p.TopMessage, SortType.Descending);
        return await store.FindAsync(predicate, limit: query.Limit, sort: sort, cancellationToken: cancellationToken);
    }
}
