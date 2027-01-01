namespace MyTelegram.QueryHandlers.MongoDB.Channel;

public class GetChannelIdsByKeywordQueryHandler(IQueryOnlyReadModelStore<ChannelReadModel> store)
    : IQueryHandler<GetChannelIdsByKeywordQuery, IReadOnlyCollection<long>>
{
    private const int MinKeywordLength = 2;
    private const int MaxLimit = 50;

    public async Task<IReadOnlyCollection<long>> ExecuteQueryAsync(GetChannelIdsByKeywordQuery query,
        CancellationToken cancellationToken)
    {
        var q = query.Keyword?.Trim();
        if (query.WithinChannels is { } allowed && !string.IsNullOrEmpty(q))
        {
            // Search a caller-authorized set, including private channels. Don't truncate it to the global top 50.
            var keyword = q.ToLowerInvariant();
            return await store.FindAsync(p => allowed.Contains(p.ChannelId) && !p.IsDeleted && p.Broadcast &&
                    (p.Title.ToLower().Contains(keyword) ||
                     (p.UserName != null && p.UserName.ToLower().Contains(keyword)) ||
                     (p.Usernames != null && p.Usernames.Any(u => u.Active && u.Username.ToLower().Contains(keyword)))),
                createResult: p => p.ChannelId, limit: allowed.Count, cancellationToken: cancellationToken);
        }
        if (string.IsNullOrEmpty(q) || q.Length < MinKeywordLength)
        {
            return Array.Empty<long>();
        }

        var limit = query.Limit <= 0 ? 20 : Math.Min(query.Limit, MaxLimit);
        var qLower = q.ToLowerInvariant();
        return await store.FindAsync(p => !p.IsDeleted &&
                                          !p.IsMonoforum &&
                                          p.Title.ToLower().Contains(qLower) &&
                                          (!string.IsNullOrEmpty(p.UserName) ||
                                           (p.Usernames != null && p.Usernames.Any(u => u.Active)) ||
                                           p.CreatorId == query.UserId),
            createResult: p => p.ChannelId,
            limit: limit, cancellationToken: cancellationToken);
    }
}
