using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Takeout;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Get a list of <a href="https://corefork.telegram.org/api/channel">channels/supergroups</a> we left, requires a <a href="https://corefork.telegram.org/api/takeout">takeout session, see here » for more info</a>.
/// Possible errors
/// Code Type Description
/// 400 TAKEOUT_INVALID The specified takeout ID is invalid.
/// 403 TAKEOUT_REQUIRED A <a href="https://corefork.telegram.org/api/takeout">takeout</a> session needs to be initialized first, <a href="https://corefork.telegram.org/api/takeout">see here » for more info</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.getLeftChannels"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetLeftChannelsHandler(
    IQueryProcessor queryProcessor,
    IChannelAppService channelAppService,
    IChatConverterService chatConverterService,
    ITakeoutSessionResolver? takeoutSessionResolver = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestGetLeftChannels, MyTelegram.Schema.Messages.IChats>
{
    private const int PageSize = 100;
    private const int MaxLoadedLeftChannels = 10_000;

    protected override async Task<MyTelegram.Schema.Messages.IChats> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Channels.RequestGetLeftChannels obj)
    {
        var takeout = TakeoutContext.CurrentSession ??
                      (takeoutSessionResolver != null ? await takeoutSessionResolver.ResolveAsync(input) : null);
        if (takeout == null || (!takeout.MessageMegagroups && !takeout.MessageChannels))
        {
            RpcErrors.RpcErrors403.TakeoutRequired.ThrowRpcError();
        }

        var offset = Math.Max(0, obj.Offset);
        var allLeftIds = await queryProcessor.ProcessAsync(
            new GetLeftChannelIdsQuery(input.UserId, OffsetChannelId: 0, Limit: MaxLoadedLeftChannels));
        if (allLeftIds == null || allLeftIds.Count == 0)
        {
            return new TChats { Chats = new TVector<IChat>() };
        }

        var distinctIds = allLeftIds.Distinct().OrderBy(id => id).ToList();
        var channelReadModels = await channelAppService.GetListAsync(distinctIds);
        var filteredIds = channelReadModels
            .Where(c => !c.IsDeleted &&
                        ((takeout!.MessageMegagroups && c.MegaGroup) ||
                         (takeout.MessageChannels && c.Broadcast) ||
                         (!c.MegaGroup && !c.Broadcast && (takeout.MessageMegagroups || takeout.MessageChannels))))
            .OrderBy(c => c.ChannelId)
            .Select(c => c.ChannelId)
            .Distinct()
            .ToList();

        var totalCount = filteredIds.Count;
        if (offset >= totalCount)
        {
            return new TChats { Chats = new TVector<IChat>() };
        }

        var pageIds = filteredIds.Skip(offset).Take(PageSize).ToList();
        var channels = await chatConverterService.GetChannelListAsync(input, pageIds);
        var orderedById = channels.GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First());
        var orderedPage = new List<IChat>(pageIds.Count);
        foreach (var id in pageIds)
        {
            if (orderedById.TryGetValue(id, out var chat))
            {
                if (chat is TChannel tChannel)
                {
                    tChannel.Left = true;
                }

                orderedPage.Add(chat);
            }
        }

        if (offset + pageIds.Count < totalCount)
        {
            return new TChatsSlice
            {
                Chats = [.. orderedPage],
                Count = totalCount
            };
        }

        return new TChats
        {
            Chats = [.. orderedPage]
        };
    }
}
