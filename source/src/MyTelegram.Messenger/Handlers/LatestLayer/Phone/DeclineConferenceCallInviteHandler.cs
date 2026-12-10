using EventFlow;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.Pts;
using MyTelegram.Domain.Aggregates.Updates;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Phone;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Phone;
/// <summary>
/// Declines a conference call invite.
/// Possible errors
/// Code Type Description
/// 400 MESSAGE_ID_INVALID The provided message id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/phone.declineConferenceCallInvite"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class DeclineConferenceCallInviteHandler(
    IMongoDatabase mongoDatabase,
    IPtsHelper ptsHelper,
    IObjectMessageSender objectMessageSender,
    IMessageAppService? messageAppService = null,
    ICommandBus? commandBus = null,
    IIdGenerator? idGenerator = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Phone.RequestDeclineConferenceCallInvite, MyTelegram.Schema.IUpdates>
{
    private readonly IMongoCollection<GroupCallDocument> _groupCallCollection =
        mongoDatabase.GetCollection<GroupCallDocument>("group_calls");

    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Phone.RequestDeclineConferenceCallInvite obj)
    {
        if (obj.MsgId <= 0)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
            return null!;
        }

        var filter = GroupCallStateHelper.Filter(new MyTelegram.Schema.TInputGroupCallInviteMessage { MsgId = obj.MsgId }, input.UserId);
        var groupCall = await _groupCallCollection.Find(filter).FirstOrDefaultAsync();
        if (groupCall == null)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
            return null!;
        }

        var invite = groupCall.InviteMessages.FirstOrDefault(message => message.UserId == input.UserId && message.MessageId == obj.MsgId);
        if (invite == null)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
            return null!;
        }

        invite.Declined = true;
        groupCall.InvitedUserIds.Remove(input.UserId);
        groupCall.Version++;
        await _groupCallCollection.ReplaceOneAsync(filter, groupCall);

        var missedAction = new MyTelegram.Schema.TMessageActionConferenceCall
        {
            CallId = groupCall.CallId,
            Missed = true,
            Video = invite.Video
        };

        // Persist the declined/missed conference call service message into MessageAggregate.
        if (messageAppService != null)
        {
            var sendInput = new SendMessageInput(
                input.ToRequestInfo() with { ReqMsgId = 0, UserId = invite.FromUserId },
                invite.FromUserId,
                new Peer(PeerType.User, input.UserId),
                string.Empty,
                Random.Shared.NextInt64(),
                sendMessageType: SendMessageType.MessageService,
                messageType: MessageType.PhoneCall,
                messageAction: missedAction,
                date: GroupCallStateHelper.CurrentDate());
            await messageAppService.SendMessageAsync([sendInput]);
        }

        var now = GroupCallStateHelper.CurrentDate();
        var selfPts = idGenerator != null
            ? await idGenerator.NextIdAsync(IdType.Pts, input.UserId)
            : await ptsHelper.IncrementPtsAsync(input.UserId, ptsHelper.GetCachedPts(input.UserId));
        var inviterPts = idGenerator != null
            ? await idGenerator.NextIdAsync(IdType.Pts, invite.FromUserId)
            : await ptsHelper.IncrementPtsAsync(invite.FromUserId, ptsHelper.GetCachedPts(invite.FromUserId));
        var selfGlobalSeqNo = idGenerator != null ? await idGenerator.NextLongIdAsync(IdType.GlobalSeqNo) : 0;
        var inviterGlobalSeqNo = idGenerator != null ? await idGenerator.NextLongIdAsync(IdType.GlobalSeqNo) : 0;
        if (idGenerator != null)
        {
            await ptsHelper.IncrementPtsAsync(input.UserId, selfPts);
            await ptsHelper.IncrementPtsAsync(invite.FromUserId, inviterPts);
        }

        var selfEdit = new MyTelegram.Schema.TUpdateEditMessage
        {
            Pts = selfPts,
            PtsCount = 1,
            Message = new MyTelegram.Schema.TMessageService
            {
                Id = obj.MsgId,
                FromId = new MyTelegram.Schema.TPeerUser { UserId = invite.FromUserId },
                PeerId = new MyTelegram.Schema.TPeerUser { UserId = invite.FromUserId },
                Date = invite.Date,
                Action = missedAction
            }
        };

        var inviterEdit = new MyTelegram.Schema.TUpdateEditMessage
        {
            Pts = inviterPts,
            PtsCount = inviterPts > 0 ? 1 : 0,
            Message = new MyTelegram.Schema.TMessageService
            {
                Id = obj.MsgId,
                FromId = new MyTelegram.Schema.TPeerUser { UserId = invite.FromUserId },
                PeerId = new MyTelegram.Schema.TPeerUser { UserId = input.UserId },
                Date = invite.Date,
                Out = true,
                Action = missedAction
            }
        };

        // Persist both edits into UpdatesReadModel so offline clients see the missed state via getDifference.
        if (commandBus != null)
        {
            await PersistEditUpdateAsync(commandBus, input.UserId, obj.MsgId, selfPts, selfGlobalSeqNo, now, selfEdit, [input.UserId, invite.FromUserId]);
            await PersistEditUpdateAsync(commandBus, invite.FromUserId, obj.MsgId, inviterPts, inviterGlobalSeqNo, now, inviterEdit, [input.UserId, invite.FromUserId]);
        }

        var selfUpdates = GroupCallStateHelper.Updates(selfEdit);
        var inviterUpdates = GroupCallStateHelper.Updates(inviterEdit);
        await objectMessageSender.PushMessageToPeerAsync(new Peer(PeerType.User, invite.FromUserId), inviterUpdates, pts: inviterPts, globalSeqNo: inviterGlobalSeqNo);

        return selfUpdates;
    }

    private static async Task PersistEditUpdateAsync(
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
