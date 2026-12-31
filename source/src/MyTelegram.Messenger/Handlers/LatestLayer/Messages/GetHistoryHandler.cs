using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Services.Services;
namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Returns the conversation history with one interlocutor / within a chat
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 406 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// 400 FROZEN_PARTICIPANT_MISSING The current account is <a href="https://corefork.telegram.org/api/auth#frozen-accounts">frozen</a>, and cannot access the specified peer.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 500 NEED_DOC_INVALID  
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 TAKEOUT_INVALID The specified takeout ID is invalid.
/// 500 VOLUME_MOVE_INVALID  
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getHistory"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetHistoryHandler(IMessageAppService messageAppService, IQueryProcessor queryProcessor, IPeerHelper peerHelper, IChannelAppService channelAppService, IGetHistoryConverterService getHistoryConverterService, IAccessHashHelper2 accessHashHelper2) : RpcResultObjectHandler<RequestGetHistory, IMessages>
{
    /// <summary>Upper bound on one history page, matching the paging limit used by the search handlers.</summary>
    private const int MaxHistoryLimit = 100;

    protected override async Task<IMessages> HandleCoreAsync(IRequestInput input, RequestGetHistory obj)
    {
        var userId = input.UserId;
        // A wrong hash is CHANNEL_INVALID for a channel and PEER_ID_INVALID for a user, as on Telegram.
        await accessHashHelper2.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, userId);
        if (peer.PeerType == PeerType.Empty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var ownerPeerId = peer.PeerType == PeerType.Channel ? peer.PeerId : userId;
        Peer? monoforumSavedPeerId = null;
        if (peer.PeerType == PeerType.Channel)
        {
            var channelMember = await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(peer.PeerId, input.UserId));
            if (channelMember?.Kicked == true)
            {
                return new TChannelMessages
                {
                    Chats = new TVector<IChat>(),
                    Messages = new TVector<IMessage>(),
                    Users = new TVector<IUser>()
                };
            }

            var channelReadModel = await channelAppService.GetAsync((long?)peer.PeerId);
            channelReadModel.ThrowExceptionIfChannelDeleted();
            // A user who checked an invite link may read the history before joining, until the
            // peek window granted by messages.checkChatInvite runs out.
            if (await channelAppService.SendRpcErrorIfNoReadAccessAsync(input, channelReadModel!))
            {
                return null!;
            }

            // In a monoforum, non-administrators may only ever see their own topic (SavedPeerId == self).
            if (channelReadModel?.IsMonoforum == true &&
                !await MonoforumAccessHelper.CanManageAllTopicsAsync(channelReadModel, userId, channelAppService))
            {
                monoforumSavedPeerId = new Peer(PeerType.User, userId);
            }
        }

        int channelHistoryMinId;
        //if (peer.PeerType == PeerType.Channel || peer.PeerType == PeerType.Chat)
        {
            var dialogReadModel = await queryProcessor.ProcessAsync(new GetDialogByIdQuery(DialogId.Create(input.UserId, peer).Value));
            channelHistoryMinId = dialogReadModel?.ChannelHistoryMinId ?? 0;
        }

        // The read-model store only applies a Mongo limit when it is > 0, so limit=0 or a negative
        // value meant "no limit at all" and returned the whole history in one response.
        var limit = obj.Limit is <= 0 or > MaxHistoryLimit ? MaxHistoryLimit : obj.Limit;

        // invokeWithMessagesRange bounds the user's personal mailbox; channels maintain their own
        // independent message ID space starting from 1 and must not be clipped by mailbox splits.
        var range = peer.PeerType != PeerType.Channel ? MessageRangeContext.CurrentRange : null;

        var r = await messageAppService.GetHistoryAsync(new GetHistoryInput
        {
            OwnerPeerId = ownerPeerId,
            SelfUserId = userId,
            AddOffset = obj.AddOffset,
            Limit = limit,
            MaxId = obj.MaxId,
            MinId = obj.MinId,
            OffsetId = obj.OffsetId,
            OffsetDate = obj.OffsetDate,
            RangeMinId = range is { IsFullRange: false } ? range.MinId : 0,
            RangeMaxId = range is { IsFullRange: false } ? range.MaxId : 0,
            Peer = peer,
            ChannelHistoryMinId = channelHistoryMinId,
            SavedPeerId = monoforumSavedPeerId
        });
        if (obj.Hash != 0 && (obj.Hash == VectorHashHelper.ComputeHash(r.MessageList.Select(p => (long)p.MessageId))
                              || obj.Hash == HistoryStateHash(r.MessageList)))
        {
            return new TMessagesNotModified { Count = r.TotalCount ?? r.MessageList.Count };
        }

        return await getHistoryConverterService.ToMessagesResponseAsync(input, r);
    }

    private static long HistoryStateHash(IEnumerable<IMessageReadModel> messages)
    {
        var hash = 0UL;
        foreach (var message in messages.OrderByDescending(p => p.Date).ThenByDescending(p => p.MessageId))
        {
            hash = VectorHashHelper.Mix(hash, message.MessageId);
            if (message.Pinned)
            {
                hash = VectorHashHelper.Mix(hash, 1);
            }

            hash = VectorHashHelper.Mix(hash, message.EditDate ?? message.Date);
        }

        return (long)hash;
    }
}
