using EventFlow;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.Pts;
using MyTelegram.Domain.Aggregates.Updates;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Phone;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Phone;
/// <summary>
/// Invite a user to a conference call.
/// Possible errors
/// Code Type Description
/// 400 GROUPCALL_INVALID The specified group call is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/phone.inviteConferenceCallParticipant"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class InviteConferenceCallParticipantHandler(
    IMongoDatabase mongoDatabase,
    IAccessHashHelper2 accessHashHelper2,
    IPeerHelper peerHelper,
    IIdGenerator idGenerator,
    IObjectMessageSender objectMessageSender,
    IMessageAppService? messageAppService = null,
    IPtsHelper? ptsHelper = null,
    ICommandBus? commandBus = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Phone.RequestInviteConferenceCallParticipant, MyTelegram.Schema.IUpdates>
{
    private readonly IMongoCollection<GroupCallDocument> _groupCallCollection =
        mongoDatabase.GetCollection<GroupCallDocument>("group_calls");

    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Phone.RequestInviteConferenceCallParticipant obj)
    {
        var filter = GroupCallStateHelper.Filter(obj.Call, input, accessHashHelper2);
        var groupCall = await _groupCallCollection.Find(filter).FirstOrDefaultAsync();
        if (groupCall == null || !groupCall.Conference || !groupCall.Active)
        {
            RpcErrors.RpcErrors400.GroupcallInvalid.ThrowRpcError();
            return null!;
        }

        // Inviting adds the target to InvitedUserIds (which grants them join rights) and pushes a
        // service message attributed to the caller, so only participants may invite.
        if (!GroupCallStateHelper.IsJoinedByUser(groupCall, input.UserId) && groupCall.CreatorId != input.UserId)
        {
            RpcErrors.RpcErrors400.GroupcallInvalid.ThrowRpcError();
            return null!;
        }

        var userId = peerHelper.GetPeer(obj.UserId, input.UserId).PeerId;
        var date = GroupCallStateHelper.CurrentDate();
        // The service message is sent from input.UserId to userId, so allocate the outbox message id from input.UserId.
        var messageId = await idGenerator.NextIdAsync(IdType.MessageId, input.UserId);
        if (!groupCall.InvitedUserIds.Contains(userId))
        {
            groupCall.InvitedUserIds.Add(userId);
        }

        groupCall.InviteMessages.RemoveAll(message => message.UserId == userId && message.MessageId == (int)messageId);
        groupCall.InviteMessages.Add(new GroupCallInviteMessageDoc
        {
            MessageId = (int)messageId,
            UserId = userId,
            FromUserId = input.UserId,
            Video = obj.Video,
            Date = date
        });
        groupCall.Version++;
        await _groupCallCollection.ReplaceOneAsync(filter, groupCall);

        var otherParticipants = new TVector<MyTelegram.Schema.IPeer>(
            groupCall.Participants
                .Where(p => p.PeerType == (int)PeerType.User && p.PeerId != userId)
                .Take(4)
                .Select(p => GroupCallStateHelper.ToPeer((PeerType)p.PeerType, p.PeerId)));
        var action = new MyTelegram.Schema.TMessageActionConferenceCall
        {
            CallId = groupCall.CallId,
            Video = obj.Video,
            OtherParticipants = otherParticipants.Count > 0 ? otherParticipants : null
        };

        // Persist the conference-call invite service message in MessageAggregate so both users'
        // chat history and updates.getDifference preserve the invite across reconnects.
        if (messageAppService != null)
        {
            var sendInput = new SendMessageInput(
                input.ToRequestInfo() with { ReqMsgId = 0 },
                input.UserId,
                new Peer(PeerType.User, userId),
                string.Empty,
                Random.Shared.NextInt64(),
                sendMessageType: SendMessageType.MessageService,
                messageType: MessageType.PhoneCall,
                messageAction: action,
                messageId: (int)messageId,
                date: date);
            await messageAppService.SendMessageAsync([sendInput]);
        }

        // Allocate real atomic PTS & GlobalSeqNo values so clients stay strictly contiguous with
        // the authoritative user PTS sequence and updates.getDifference cursors.
        var targetPts = await idGenerator.NextIdAsync(IdType.Pts, userId);
        var selfPts = await idGenerator.NextIdAsync(IdType.Pts, input.UserId);
        var targetGlobalSeqNo = await idGenerator.NextLongIdAsync(IdType.GlobalSeqNo);
        var selfGlobalSeqNo = await idGenerator.NextLongIdAsync(IdType.GlobalSeqNo);
        if (ptsHelper != null)
        {
            await ptsHelper.IncrementPtsAsync(userId, targetPts);
            await ptsHelper.IncrementPtsAsync(input.UserId, selfPts);
        }

        var targetUpdate = new MyTelegram.Schema.TUpdateNewMessage
        {
            Pts = targetPts,
            PtsCount = targetPts > 0 ? 1 : 0,
            Message = new MyTelegram.Schema.TMessageService
            {
                Id = (int)messageId,
                FromId = new MyTelegram.Schema.TPeerUser { UserId = input.UserId },
                PeerId = new MyTelegram.Schema.TPeerUser { UserId = input.UserId },
                Date = date,
                Action = action,
                Out = false
            }
        };

        var selfUpdate = new MyTelegram.Schema.TUpdateNewMessage
        {
            Pts = selfPts,
            PtsCount = selfPts > 0 ? 1 : 0,
            Message = new MyTelegram.Schema.TMessageService
            {
                Id = (int)messageId,
                FromId = new MyTelegram.Schema.TPeerUser { UserId = input.UserId },
                PeerId = new MyTelegram.Schema.TPeerUser { UserId = userId },
                Date = date,
                Action = action,
                Out = true
            }
        };

        if (commandBus != null)
        {
            await PersistUpdateAsync(commandBus, userId, (int)messageId, targetPts, targetGlobalSeqNo, date, targetUpdate, [input.UserId, userId]);
            await PersistUpdateAsync(commandBus, input.UserId, (int)messageId, selfPts, selfGlobalSeqNo, date, selfUpdate, [input.UserId, userId]);
        }

        var targetUpdates = GroupCallStateHelper.Updates(targetUpdate);
        await objectMessageSender.PushMessageToPeerAsync(new Peer(PeerType.User, userId), targetUpdates, pts: targetPts, globalSeqNo: targetGlobalSeqNo);

        return GroupCallStateHelper.Updates(selfUpdate);
    }

    private static async Task PersistUpdateAsync(
        ICommandBus commandBus,
        long ownerPeerId,
        int messageId,
        int pts,
        long globalSeqNo,
        int date,
        MyTelegram.Schema.IUpdate update,
        List<long> users)
    {
        await commandBus.PublishAsync(new CreateUpdatesCommand(
            UpdatesId.New,
            ownerPeerId,
            excludeAuthKeyId: null,
            excludeUserId: null,
            onlySendToUserId: null,
            onlySendToThisAuthKeyId: null,
            UpdatesType.Updates,
            pts,
            messageId,
            date,
            globalSeqNo,
            [update],
            users: users,
            chats: null));

        if (pts > 0)
        {
            await commandBus.PublishAsync(new UpdatePtsCommand(
                PtsId.Create(ownerPeerId),
                ownerPeerId,
                0,
                pts,
                globalSeqNo,
                0,
                messageId));
        }
    }
}
