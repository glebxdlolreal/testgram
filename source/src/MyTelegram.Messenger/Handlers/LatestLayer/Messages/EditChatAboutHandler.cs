using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Edit the description of a <a href="https://corefork.telegram.org/api/channel">group/supergroup/channel</a>.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 CHAT_ABOUT_NOT_MODIFIED About text has not changed.
/// 400 CHAT_ABOUT_TOO_LONG Chat about too long.
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// 403 CHAT_WRITE_FORBIDDEN You can't write in this chat.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.editChatAbout"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class EditChatAboutHandler(
    ICommandBus commandBus,
    IPeerHelper peerHelper,
    IChannelAppService channelAppService,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IAccessHashHelper2 accessHashHelper2,
    IFromMessagePeerResolver fromMessagePeerResolver,
    IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestEditChatAbout, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestEditChatAbout obj)
    {
        long channelId;
        bool isBasicChat = false;

        switch (obj.Peer)
        {
            case TInputPeerChannel inputPeerChannel:
                await accessHashHelper2.CheckAccessHashAsync(input, inputPeerChannel);
                channelId = inputPeerChannel.ChannelId;
                break;
            case TInputPeerChannelFromMessage fromMessage:
                channelId = await fromMessagePeerResolver.ResolveChannelIdAsync(
                    input,
                    fromMessage.Peer,
                    fromMessage.MsgId,
                    fromMessage.ChannelId);
                break;
            case TInputPeerChat inputPeerChat:
                if (inputPeerChat.ChatId <= 0)
                {
                    RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
                }
                channelId = inputPeerChat.ChatId;
                isBasicChat = true;
                break;
            default:
                var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
                if (peer.PeerType is PeerType.Channel or PeerType.Chat)
                {
                    channelId = peer.PeerId;
                    isBasicChat = peer.PeerType == PeerType.Chat;
                    break;
                }

                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                return new TBoolFalse();
        }

        var channel = await channelAppService.GetAsync((long?)channelId);
        if (channel == null || channel.IsDeleted)
        {
            if (isBasicChat)
            {
                RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
            }
            else
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }
        }

        if (obj.About?.Length > MyTelegramConsts.ChatAboutMaxLength)
        {
            RpcErrors.RpcErrors400.ChatAboutTooLong.ThrowRpcError();
        }

        await channelAdminRightsChecker.CheckAdminRightAsync(
            channelId,
            input.UserId,
            r => r.ChangeInfo,
            RpcErrors.RpcErrors400.ChatAdminRequired);

        // Read before publishing: the command updates the read model asynchronously.
        var channelFull = await channelAppService.GetChannelFullAsync(channelId);
        var currentAbout = channelFull?.About ?? string.Empty;
        var nextAbout = obj.About ?? string.Empty;
        if (string.Equals(currentAbout, nextAbout, StringComparison.Ordinal))
        {
            RpcErrors.RpcErrors400.ChatAboutNotModified.ThrowRpcError();
        }

        var command = new EditChannelAboutCommand(
            ChannelId.Create(channelId),
            input.ToRequestInfo(),
            input.UserId,
            obj.About);
        await commandBus.PublishAsync(command, CancellationToken.None);

        await AdminLogHelper.LogChangeAbout(
            mongoDatabase,
            channelId,
            input.UserId,
            currentAbout,
            nextAbout);

        return null!;
    }
}
