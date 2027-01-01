using MyTelegram.Schema.Feed;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Services.Feed;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Feed;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/feed.getHiddenChannels" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ?] [Bot ?] [Anonymous ?]
/// </remarks>
internal sealed class GetHiddenChannelsHandler(
    IFeedHiddenChannelsStore store,
    IQueryProcessor queries,
    IChatConverterService chats)
    : RpcResultObjectHandler<MyTelegram.Schema.Feed.RequestGetHiddenChannels, MyTelegram.Schema.Feed.IHiddenChannels>
{
    private static readonly ConcurrentDictionary<long, long> LastCleanupByUser = new();

    protected override async Task<MyTelegram.Schema.Feed.IHiddenChannels> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Feed.RequestGetHiddenChannels obj)
    {
        var limit = Math.Clamp(obj.Limit, 1, 100);
        long? afterDate = null;
        long? afterChannel = null;
        if (!string.IsNullOrWhiteSpace(obj.Offset))
        {
            var parts = obj.Offset.Split(':');
            var parsedDate = 0L;
            var parsedChannel = 0L;
            if (parts.Length != 2 || !long.TryParse(parts[0], out parsedDate) ||
                !long.TryParse(parts[1], out parsedChannel) || parsedDate <= 0 || parsedChannel <= 0)
                RpcErrors.RpcErrors400.OffsetInvalid.ThrowRpcError();
            afterDate = parsedDate;
            afterChannel = parsedChannel;
        }

        if (ShouldRunCleanup(input.UserId, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
            await RemoveDeletedChannelsAsync(input.UserId);
        IReadOnlyCollection<long>? matchingChannelIds = null;
        var keyword = obj.Query?.Trim().TrimStart('@');
        if (!string.IsNullOrEmpty(keyword))
        {
            var hidden = await store.GetHiddenIdsAsync(input.UserId);
            matchingChannelIds = hidden.Count == 0 ? [] : await queries.ProcessAsync(
                new GetChannelIdsByKeywordQuery(input.UserId, keyword, hidden.Count, hidden));
        }

        var count = (int)Math.Min(int.MaxValue, await store.CountAsync(input.UserId, matchingChannelIds));
        var page = await store.GetPageAsync(input.UserId, afterDate, afterChannel, limit + 1, matchingChannelIds);
        var hasMore = page.Length > limit;
        var valid = page.Take(limit).ToArray();
        var channelIds = valid.Select(x => x.ChannelId).ToList();
        var tlChats = channelIds.Count == 0 ? [] : await chats.GetChannelListAsync(input, channelIds);
        var next = hasMore ? $"{valid[^1].HiddenAt}:{valid[^1].ChannelId}" : string.Empty;
        return new THiddenChannels
        {
            Count = count,
            Chats = [.. tlChats],
            Users = [],
            Items = [.. valid.Select(x => (IHiddenChannel)new THiddenChannel { Peer = new TPeerChannel { ChannelId = x.ChannelId }, HiddenAt = (int)x.HiddenAt })],
            NextOffset = next
        };
    }

    internal static bool ShouldRunCleanup(long userId, long now)
    {
        while (true)
        {
            if (LastCleanupByUser.TryGetValue(userId, out var lastRun))
            {
                if (now - lastRun < 3600) return false;
                if (LastCleanupByUser.TryUpdate(userId, now, lastRun)) return true;
            }
            else if (LastCleanupByUser.TryAdd(userId, now))
            {
                return true;
            }
        }
    }

    private async Task RemoveDeletedChannelsAsync(long userId)
    {
        const int batchSize = 100;
        long? afterDate = null;
        long? afterChannel = null;
        while (true)
        {
            var rows = await store.GetPageAsync(userId, afterDate, afterChannel, batchSize);
            if (rows.Length == 0) return;
            var channels = await queries.ProcessAsync(new GetChannelByChannelIdListQuery(rows
                .Select(row => row.ChannelId).Distinct().ToList()));
            var existing = channels.Where(channel => !channel.IsDeleted)
                .Select(channel => channel.ChannelId).ToHashSet();
            await store.RemoveAsync(userId, rows.Where(row => !existing.Contains(row.ChannelId))
                .Select(row => row.ChannelId).Distinct().ToArray());
            afterDate = rows[^1].HiddenAt;
            afterChannel = rows[^1].ChannelId;
            if (rows.Length < batchSize) return;
        }
    }
}
