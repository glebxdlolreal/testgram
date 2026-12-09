
namespace MyTelegram.QueryHandlers.InMemory.Channel;

public class
    GetMegaGroupByUserIdQueryHandler(
        IQueryOnlyReadModelStore<ChannelReadModel> store,
        IQueryOnlyReadModelStore<ChatAdminReadModel> chatAdminStore) : IQueryHandler<GetMegaGroupByUserIdQuery, IReadOnlyCollection<IChannelReadModel>>
{
    public async Task<IReadOnlyCollection<IChannelReadModel>> ExecuteQueryAsync(GetMegaGroupByUserIdQuery query,
        CancellationToken cancellationToken)
    {
        // Supergroups the user owns or can change the info of, eligible to become a discussion group
        var adminReadModels = await chatAdminStore.FindAsync(p => p.UserId == query.UserId, cancellationToken: cancellationToken);
        var adminChannelIds = adminReadModels.Where(p => p.IsCreator || p.AdminRights.ChangeInfo).Select(p => p.PeerId).ToList();

        return await store.FindAsync(
            p => (p.CreatorId == query.UserId || adminChannelIds.Contains(p.ChannelId)) &&
                 p.MegaGroup && !p.Broadcast && !p.IsDeleted && !p.Forum && !p.IsMonoforum &&
                 p.LinkedChatId == null,
            cancellationToken: cancellationToken);
    }
}