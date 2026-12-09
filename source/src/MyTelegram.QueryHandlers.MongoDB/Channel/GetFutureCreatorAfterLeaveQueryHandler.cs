namespace MyTelegram.QueryHandlers.MongoDB.Channel;

public class GetFutureCreatorAfterLeaveQueryHandler
    (IQueryOnlyReadModelStore<ChannelMemberReadModel> store) : IQueryHandler<GetFutureCreatorAfterLeaveQuery, long?>
{
    public async Task<long?> ExecuteQueryAsync(GetFutureCreatorAfterLeaveQuery query,
        CancellationToken cancellationToken)
    {
        // Prefer the earliest-joined active human admin before falling back to ordinary active human members.
        var adminUserId = await store.FirstOrDefaultAsync(
            p => p.ChannelId == query.ChannelId
                 && p.UserId != query.CurrentCreatorUserId
                 && !p.Left
                 && !p.Kicked
                 && !p.IsBot
                 && p.IsAdmin,
            p => (long?)p.UserId,
            new SortOptions<ChannelMemberReadModel>(p => p.Date, SortType.Ascending),
            cancellationToken);

        if (adminUserId.HasValue)
        {
            return adminUserId;
        }

        return await store.FirstOrDefaultAsync(
            p => p.ChannelId == query.ChannelId
                 && p.UserId != query.CurrentCreatorUserId
                 && !p.Left
                 && !p.Kicked
                 && !p.IsBot,
            p => (long?)p.UserId,
            new SortOptions<ChannelMemberReadModel>(p => p.Date, SortType.Ascending),
            cancellationToken);
    }
}