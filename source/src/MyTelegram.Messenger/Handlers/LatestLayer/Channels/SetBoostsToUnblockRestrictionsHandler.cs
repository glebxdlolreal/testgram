using MyTelegram.Messenger.Services.Caching;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Admins with <a href="https://corefork.telegram.org/constructor/chatAdminRights">ban_users admin rights »</a> may allow users that apply a certain number of <a href="https://corefork.telegram.org/api/boost">boosts »</a> to the group to bypass <a href="https://corefork.telegram.org/method/channels.toggleSlowMode">slow mode »</a> and <a href="https://corefork.telegram.org/api/rights#default-rights">other »</a> supergroup restrictions, see <a href="https://corefork.telegram.org/api/boost#bypass-slowmode-and-chat-restrictions">here »</a> for more info.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.setBoostsToUnblockRestrictions"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SetBoostsToUnblockRestrictionsHandler(
    IAccessHashHelper2 accessHashHelper2,
    IChannelAppService channelAppService,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    ICommandBus commandBus,
    IEventBus eventBus)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestSetBoostsToUnblockRestrictions, MyTelegram.Schema.IUpdates>
{
    private const int MaxUnblockBoosts = 8;

    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Channels.RequestSetBoostsToUnblockRestrictions obj)
    {
        if (obj.Channel is not TInputChannel inputChannel)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return null!;
        }

        await accessHashHelper2.CheckAccessHashAsync(input, obj.Channel);

        var channelReadModel = await channelAppService.GetAsync((long?)inputChannel.ChannelId);
        if (channelReadModel == null || channelReadModel.Broadcast || channelReadModel.IsMonoforum)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return null!;
        }

        await channelAdminRightsChecker.CheckAdminRightAsync(inputChannel.ChannelId, input.UserId, p => p.BanUsers);

        if (obj.Boosts < 0 || obj.Boosts > MaxUnblockBoosts)
        {
            new RpcError(400, "BOOSTS_INVALID").ThrowRpcError();
        }

        var command = new SetBoostsToUnblockRestrictionsCommand(
            ChannelId.Create(inputChannel.ChannelId),
            input.ToRequestInfo(),
            obj.Boosts);
        await commandBus.PublishAsync(command);
        channelAppService.InvalidateCache(inputChannel.ChannelId);
        await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(inputChannel.ChannelId));

        return null!;
    }
}
