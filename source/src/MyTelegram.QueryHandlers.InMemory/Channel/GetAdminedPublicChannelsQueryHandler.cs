namespace MyTelegram.QueryHandlers.InMemory.Channel;

public class GetAdminedPublicChannelsQueryHandler(IQueryOnlyReadModelStore<ChannelReadModel> store)
    : IQueryHandler<GetAdminedPublicChannelsQuery, IReadOnlyCollection<IChannelReadModel>>
{
    public async Task<IReadOnlyCollection<IChannelReadModel>> ExecuteQueryAsync(GetAdminedPublicChannelsQuery query, CancellationToken cancellationToken)
    {
        var owned = await store.FindAsync(
            p => p.CreatorId == query.UserId && !p.IsDeleted,
            cancellationToken: cancellationToken);

        IEnumerable<ChannelReadModel> filtered = query.ForCommunityPeer
            ? owned.Where(c => !c.IsMonoforum) : owned.Where(HasActivePublicUsername);
        if (query.ForPersonal)
        {
            filtered = filtered.Where(p => p.Broadcast);
        }

        if (query.ByLocation)
        {
            filtered = filtered.Where(p => !string.IsNullOrEmpty(p.Address) || p.GeoPoint != null);
        }

        return filtered.ToList();
    }

    private static bool HasActivePublicUsername(ChannelReadModel channel) =>
        !string.IsNullOrEmpty(channel.UserName) ||
        (channel.Usernames != null && channel.Usernames.Any(u => u.Active && !string.IsNullOrEmpty(u.Username)));
}
