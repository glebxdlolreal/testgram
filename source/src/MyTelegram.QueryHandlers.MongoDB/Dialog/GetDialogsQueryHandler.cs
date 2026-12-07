namespace MyTelegram.QueryHandlers.MongoDB.Dialog;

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
        // When IncludeAllFolders is true (e.g. takeout export with no explicit folder_id), return both
        // main and archived dialogs so archived chats are exported without requiring folder_id=1.
        // Otherwise an absent folder_id means the main list (FolderId == null || FolderId == 0).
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
