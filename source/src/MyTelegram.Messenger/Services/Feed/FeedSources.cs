namespace MyTelegram.Messenger.Services.Feed;

public interface IFeedSources
{
    Task<(TFeedSettings Settings, IReadOnlyCollection<long> Channels)> ResolveAsync(
        long userId, int filterId, IFeedSourcesSettings? changes, bool excludeHidden = false);
}

internal sealed class FeedSources(IQueryProcessor queries, IFeedSettingsStore store, IFeedHiddenChannelsStore hidden)
    : IFeedSources, ITransientDependency
{
    public async Task<(TFeedSettings Settings, IReadOnlyCollection<long> Channels)> ResolveAsync(
        long userId, int filterId, IFeedSourcesSettings? changes, bool excludeHidden = false)
    {
        if (filterId != 0 || changes?.FilterIds != null)
        {
            var filters = await queries.ProcessAsync(new GetDialogFiltersQuery(userId));
            var valid = filters.Select(x => x.Filter.Id).Where(id => id > 0).ToHashSet();
            if (filterId != 0 && !valid.Contains(filterId) || changes?.FilterIds?.Any(id => !valid.Contains(id)) == true)
                RpcErrors.RpcErrors400.FilterIdInvalid.ThrowRpcError();
        }

        // https://corefork.telegram.org/constructor/feedSourcesSettings: absent list preserves folders.
        var settings = changes == null
            ? await store.GetAsync(userId)
            : await store.UpdateAsync(userId, current =>
            {
                current.ExcludeArchive = changes.ExcludeArchive;
                if (changes.FilterIds != null)
                    current.FilterIds = [.. changes.FilterIds.Distinct().Order()];
            });

        var joined = await queries.ProcessAsync(new GetAllJoinedChannelIdListQuery(userId, ActiveOnly: true));
        var joinedIds = joined.Where(id => id > 0).ToHashSet();
        var ids = joinedIds.ToHashSet();
        if (excludeHidden)
            ids.ExceptWith(await hidden.GetHiddenIdsAsync(userId));
        async Task<IEnumerable<long>> Folder(int id)
        {
            if (ids.Count == 0) return [];
            var dialogs = await queries.ProcessAsync(new GetDialogsQuery(
                userId, null, null, new OffsetInfo(), ids.Count + 1, ids.ToList(), id));
            return dialogs.Where(d => d.ToPeerType == PeerType.Channel).Select(d => d.ToPeerId);
        }

        if (filterId > 0) ids.IntersectWith(await Folder(filterId));
        if (settings.FilterIds.Count > 0)
        {
            var selected = new HashSet<long>();
            foreach (var id in settings.FilterIds) selected.UnionWith(await Folder(id));
            ids.IntersectWith(selected);
        }
        if (settings.ExcludeArchive) ids.ExceptWith(await Folder(1));
        if (joinedIds.Count > 0)
        {
            var inNews = await queries.ProcessAsync(new GetInNewsChannelIdListQuery(
                userId, MyTelegram.Messenger.Handlers.LatestLayer.Channels.EditChannelNewsHandler.CollectionName));
            ids.UnionWith(inNews.Where(joinedIds.Contains));
        }
        return (settings, ids);
    }
}
