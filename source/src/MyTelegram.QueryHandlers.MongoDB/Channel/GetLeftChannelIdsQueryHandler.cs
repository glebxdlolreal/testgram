namespace MyTelegram.QueryHandlers.MongoDB.Channel;

public class GetLeftChannelIdsQueryHandler(
    IQueryOnlyReadModelStore<ChannelMemberReadModel> store)
    : IQueryHandler<GetLeftChannelIdsQuery, IReadOnlyCollection<long>>
{
    public async Task<IReadOnlyCollection<long>> ExecuteQueryAsync(GetLeftChannelIdsQuery query,
        CancellationToken cancellationToken)
    {
        Expression<Func<ChannelMemberReadModel, bool>> predicate = p => p.UserId == query.UserId && p.Left;
        predicate = predicate.WhereIf(query.ChannelIds?.Count > 0, p => query.ChannelIds!.Contains(p.ChannelId));

        // channels.getLeftChannels takes an item count offset (0, 100, 200, ...), not a ChannelId floor.
        var skip = Math.Max(0, query.OffsetChannelId);
        var sort = new SortOptions<ChannelMemberReadModel>(p => p.ChannelId, SortType.Ascending);

        return await store.FindAsync(predicate, p => p.ChannelId, skip: skip, limit: query.Limit, sort: sort, cancellationToken: cancellationToken);
    }
}
