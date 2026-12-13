using MyTelegram.Messenger.Services.Emoji;
using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Sends a current user typing event (see <a href="https://corefork.telegram.org/type/SendMessageAction">SendMessageAction</a> for all event types) to a conversation partner or group.
/// Possible errors
/// Code Type Description
/// 400 BUSINESS_CONNECTION_INVALID The <code>connection_id</code> passed to the wrapping <a href="https://corefork.telegram.org/api/business">invokeWithBusinessConnection</a> call is invalid.
/// 400 BUSINESS_PEER_INVALID Messages can't be set to the specified peer through the current <a href="https://corefork.telegram.org/api/business#connected-bots">business connection</a>.
/// 400 BUSINESS_PEER_USAGE_MISSING You cannot send a message to a user through a <a href="https://corefork.telegram.org/api/business#connected-bots">business connection</a> if the user hasn't recently contacted us.
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 406 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 403 CHAT_WRITE_FORBIDDEN You can't write in this chat.
/// 403 GROUPCALL_FORBIDDEN The group call has already ended.
/// 400 INPUT_USER_DEACTIVATED The specified user was deleted.
/// 400 MESSAGE_TOO_LONG The provided message is too long.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 406 PEER_ID_INVALID The provided peer id is invalid.
/// 400 USER_BANNED_IN_CHANNEL You're banned from sending messages in supergroups/channels.
/// 403 USER_IS_BLOCKED You were blocked by this user.
/// 400 USER_IS_BOT Bots can't send messages to other bots.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.setTyping"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class SetTypingHandler(IPeerHelper peerHelper, IObjectMessageSender messageSender, IBlockCacheAppService blockCacheAppService, IChannelAppService channelAppService, IEmojiInteractionMsgIdMapper emojiInteractionMsgIdMapper, ILiveDraftService liveDrafts) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSetTyping, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestSetTyping obj)
    {
        var userId = input.UserId;
        var peer = peerHelper.GetPeer(obj.Peer, userId);
        if (LiveDraftService.IsLive(obj.Action) && peer.PeerType != PeerType.User) RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        IUpdate? update = null;
        switch (peer.PeerType)
        {
            case PeerType.Unknown:
                break;
            case PeerType.Self:
                break;
            case PeerType.User:
                if (await blockCacheAppService.IsBlockedAsync(peer.PeerId, userId))
                {
                    RpcErrors.RpcErrors403.UserIsBlocked.ThrowRpcError();
                }

                if (await blockCacheAppService.IsBlockedAsync(userId, peer.PeerId))
                {
                    return new TBoolTrue();
                }

                // An emoji interaction names a message by the clicking user's own id, and the two sides
                // of a private chat number their messages separately, so it has to be translated.
                // See https://corefork.telegram.org/api/animated-emojis#emoji-reactions
                var action = await emojiInteractionMsgIdMapper.TranslateAsync(input, peer, obj.Action);
                if (action == null)
                {
                    return new TBoolTrue();
                }

                var prepared = await liveDrafts.PrepareAsync(input, obj, peer);
                update = new TUpdateUserTyping
                {
                    Action = LiveDraftService.IsLive(obj.Action) ? prepared.Action : action,
                    TopMsgId = prepared.Topic,
                    UserId = userId
                };

                break;
            case PeerType.Chat:
                update = new TUpdateChatUserTyping
                {
                    Action = obj.Action,
                    ChatId = peer.PeerId,
                    FromId = new TPeerUser
                    {
                        UserId = userId
                    }
                    //UserId = session.UserId
                };
                break;
            case PeerType.Channel:
                var channelReadModel = await channelAppService.GetAsync((long?)peer.PeerId);
                if (channelReadModel == null)
                {
                    RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
                }

                if (await channelAppService.SendRpcErrorIfNotChannelMemberAsync(input, channelReadModel!))
                {
                    return null!;
                }

                var admin = channelReadModel!.AdminList.FirstOrDefault(p => p.UserId == input.UserId);
                if (admin?.AdminRights.Anonymous ?? false)
                {
                    return new TBoolTrue();
                }

                update = new TUpdateChannelUserTyping
                {
                    Action = obj.Action,
                    ChannelId = peer.PeerId,
                    TopMsgId = obj.TopMsgId,
                    //UserId = session.UserId,
                    FromId = new TPeerUser
                    {
                        UserId = userId
                    }
                };
                break;
            default:
                throw new ArgumentOutOfRangeException();
        }

        if (update == null)
        {
            return new TBoolTrue();
        }

        await liveDrafts.CheckRateAsync(input, peer);
        var updateShort = new TUpdateShort
        {
            Date = CurrentDate,
            Update = update
        };
        await messageSender.PushMessageToPeerAsync(peer, updateShort, excludeAuthKeyId: input.PermAuthKeyId);
        return new TBoolTrue();
    }
}