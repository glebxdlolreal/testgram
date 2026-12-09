using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Channels;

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
    IEventBus eventBus,
    IChannelInputResolver? channelInputResolver = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestSetBoostsToUnblockRestrictions, MyTelegram.Schema.IUpdates>
{
    private const int MaxUnblockBoosts = 8;

    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Channels.RequestSetBoostsToUnblockRestrictions obj)
    {
        long channelId;
        if (channelInputResolver != null)
        {
            channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        }
        else if (obj.Channel is TInputChannel inputChannel)
        {
            await accessHashHelper2.CheckAccessHashAsync(input, obj.Channel);
            channelId = inputChannel.ChannelId;
        }
        else
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return null!;
        }

        var channelReadModel = await channelAppService.GetAsync((long?)channelId);
        if (channelReadModel == null || channelReadModel.Broadcast || channelReadModel.IsMonoforum)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return null!;
        }

        await channelAdminRightsChecker.CheckAdminRightAsync(channelId, input.UserId, p => p.BanUsers);

        if (obj.Boosts < 0 || obj.Boosts > MaxUnblockBoosts)
        {
            new RpcError(400, "BOOSTS_INVALID").ThrowRpcError();
        }

        var command = new SetBoostsToUnblockRestrictionsCommand(
            ChannelId.Create(channelId),
            input.ToRequestInfo(),
            obj.Boosts);
        await commandBus.PublishAsync(command);
        channelAppService.InvalidateCache(channelId);
        await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(channelId));

        return null!;
    }
}
