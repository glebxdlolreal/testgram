using MyTelegram.Messenger.Extensions;
using MyTelegram.Messenger.Services.Caching;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Disable ads on the specified channel, for all users. Available only after reaching at least the <a href="https://corefork.telegram.org/api/boost">boost level »</a> specified in the <a href="https://corefork.telegram.org/api/config#channel-restrict-sponsored-level-min"><code>channel_restrict_sponsored_level_min</code> »</a> config parameter.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.restrictSponsoredMessages"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class RestrictSponsoredMessagesHandler(
    IAccessHashHelper2 accessHashHelper2,
    IChannelAppService channelAppService,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IBoostLevelCalculator boostLevelCalculator,
    IAppConfigHelper appConfigHelper,
    ICommandBus commandBus,
    IEventBus eventBus)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestRestrictSponsoredMessages, MyTelegram.Schema.IUpdates>
{
    private const int DefaultMinLevel = 50;

    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Channels.RequestRestrictSponsoredMessages obj)
    {
        if (obj.Channel is not TInputChannel inputChannel)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return null!;
        }

        await accessHashHelper2.CheckAccessHashAsync(input, obj.Channel);

        var channelId = inputChannel.ChannelId;
        var channelReadModel = await channelAppService.GetAsync((long?)channelId);
        if (channelReadModel == null || !channelReadModel.Broadcast || channelReadModel.IsMonoforum)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return null!;
        }

        await channelAdminRightsChecker.ThrowIfNotChannelOwnerAsync(channelId, input.UserId);

        if (obj.Restricted)
        {
            var minLevel = appConfigHelper.GetInt32Value("channel_restrict_sponsored_level_min", DefaultMinLevel);
            var currentLevel = await boostLevelCalculator.GetLevelAsync(channelId);
            if (currentLevel < minLevel)
            {
                RpcErrors.RpcErrors400.BoostsRequired.ThrowRpcError();
                return null!;
            }
        }

        var command = new RestrictSponsoredMessagesCommand(
            ChannelId.Create(channelId),
            input.ToRequestInfo(),
            obj.Restricted);
        await commandBus.PublishAsync(command);
        channelAppService.InvalidateCache(channelId);
        await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(channelId));

        return null!;
    }
}
