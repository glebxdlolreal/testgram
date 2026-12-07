using MyTelegram.Messenger.Services.Profile;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Changes the main profile tab of a channel, see <a href="https://corefork.telegram.org/api/profile#tabs">here »</a> for more info.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.setMainProfileTab"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// Layer 223: channels.setMainProfileTab#3583fcb1 channel:InputChannel tab:ProfileTab = Bool;
/// </remarks>
internal sealed class SetMainProfileTabHandler(
    ICommandBus commandBus,
    IAccessHashHelper2 accessHashHelper,
    IFromMessagePeerResolver fromMessagePeerResolver,
    IChannelAppService channelAppService,
    IChannelAdminRightsChecker channelAdminRightsChecker)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestSetMainProfileTab, IBool>, IObjectHandler
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input,
        MyTelegram.Schema.Channels.RequestSetMainProfileTab obj)
    {
        var tabName = ProfileTabHelper.ToTabName(obj.Tab);
        if (tabName == null)
        {
            RpcErrors.RpcErrors400.InputConstructorInvalid.ThrowRpcError();
        }

        long channelId;
        switch (obj.Channel)
        {
            case TInputChannel inputChannel:
                await accessHashHelper.CheckAccessHashAsync(input, inputChannel);
                channelId = inputChannel.ChannelId;
                break;
            case TInputChannelFromMessage inputChannelFromMessage:
                channelId = await fromMessagePeerResolver.ResolveChannelIdAsync(
                    input,
                    inputChannelFromMessage.Peer,
                    inputChannelFromMessage.MsgId,
                    inputChannelFromMessage.ChannelId);
                break;
            default:
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
                return null!;
        }

        var channel = await channelAppService.GetAsync(channelId);
        if (channel == null || channel.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        }

        if (!ProfileTabHelper.IsAllowedForChannel(tabName!, channel!.Broadcast))
        {
            RpcErrors.RpcErrors400.BroadcastRequired.ThrowRpcError();
        }

        await channelAdminRightsChecker.CheckAdminRightAsync(obj.Channel, input.UserId, p => p.ChangeInfo);

        var command = new MyTelegram.Domain.Aggregates.Channel.SetMainProfileTabCommand(
            ChannelId.Create(channelId),
            input.ToRequestInfo(),
            tabName);
        await commandBus.PublishAsync(command);

        return null!;
    }
}
