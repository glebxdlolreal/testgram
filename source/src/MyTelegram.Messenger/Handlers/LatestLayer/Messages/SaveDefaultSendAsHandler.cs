using MyTelegram.Domain.Aggregates.UserConfig;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Change the default peer that should be used when sending messages, reactions, poll votes to a specific group
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 SEND_AS_PEER_INVALID You can't send messages as the specified peer.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.saveDefaultSendAs"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SaveDefaultSendAsHandler(ICommandBus commandBus, IPeerHelper peerHelper,
    IMessageAppService messageAppService, IChannelAppService channelAppService,
    IFromMessagePeerResolver fromMessageResolver, IAccessHashHelper2 accessHashHelper) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSaveDefaultSendAs, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestSaveDefaultSendAs obj)
    {
        foreach (var target in new[] { obj.Peer, obj.SendAs })
        {
            if (target is TInputPeerChannelFromMessage ch)
                await fromMessageResolver.ResolveChannelIdAsync(input, ch.Peer, ch.MsgId, ch.ChannelId);
            else if (target is TInputPeerUserFromMessage user)
                await fromMessageResolver.ResolveUserIdAsync(input, user.Peer, user.MsgId, user.UserId);
            else
                await accessHashHelper.CheckAccessHashAsync(input, target);
        }

        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer.PeerType != PeerType.Channel)
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();

        var channel = await channelAppService.GetAsync((long?)peer.PeerId);
        if (channel == null)
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        if (await channelAppService.SendRpcErrorIfNotChannelMemberAsync(input, channel!))
            return null!;
        var sendAsPeer = peerHelper.GetPeer(obj.SendAs, input.UserId);
        await messageAppService.CheckSendAsAsync(input.UserId, peer, sendAsPeer);
        var key = UserConfigId.SendAsKey(peer.PeerId);
        var command = new UpdateUserConfigCommand(UserConfigId.Create(input.UserId, key), input.ToRequestInfo(), input.UserId, key, sendAsPeer.PeerId.ToString());
        await commandBus.PublishAsync(command);
        return new TBoolTrue();
    }
}