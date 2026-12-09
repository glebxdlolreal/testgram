using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Services.Phone;

/// <summary>
/// Sweeps scheduled group calls whose <see cref="GroupCallDocument.ScheduleDate"/> has arrived
/// (auto-starting them, posting <c>messageActionGroupCall</c>, and notifying subscribers + chat)
/// and sends a pre-start reminder push within 5 minutes of the scheduled time.
/// </summary>
public sealed class ScheduledGroupCallService(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IObjectMessageSender objectMessageSender,
    IMessageAppService messageAppService,
    ILogger<ScheduledGroupCallService> logger)
{
    private const int ReminderWindowSeconds = 300;
    private readonly IMongoCollection<GroupCallDocument> _groupCallCollection =
        mongoDatabase.GetCollection<GroupCallDocument>("group_calls");

    public async Task<int> ProcessDueAsync(CancellationToken cancellationToken = default)
    {
        var now = GroupCallStateHelper.CurrentDate();
        var startedCount = 0;

        // 1. Auto-start scheduled calls whose ScheduleDate <= now.
        var dueFilter = Builders<GroupCallDocument>.Filter.And(
            Builders<GroupCallDocument>.Filter.Eq(c => c.Active, true),
            Builders<GroupCallDocument>.Filter.Ne(c => c.ScheduleDate, null),
            Builders<GroupCallDocument>.Filter.Lte(c => c.ScheduleDate, now));

        var dueCalls = await _groupCallCollection
            .Find(dueFilter)
            .ToListAsync(cancellationToken);

        foreach (var call in dueCalls)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (!call.ScheduleDate.HasValue || call.ScheduleDate.Value > now)
            {
                continue;
            }

            var scheduledDate = call.ScheduleDate.Value;
            var subscribers = call.ScheduleStartSubscriberIds.ToList();

            // Atomic CAS on ScheduleDate so multiple instances or a concurrent manual StartScheduledGroupCallHandler
            // never start the same scheduled call twice.
            var claimFilter = Builders<GroupCallDocument>.Filter.And(
                Builders<GroupCallDocument>.Filter.Eq(c => c.CallId, call.CallId),
                Builders<GroupCallDocument>.Filter.Eq(c => c.Active, true),
                Builders<GroupCallDocument>.Filter.Eq(c => c.ScheduleDate, scheduledDate));
            var update = Builders<GroupCallDocument>.Update
                .Set(c => c.ScheduleDate, null)
                .Set(c => c.ScheduleReminderSent, true)
                .Set(c => c.ScheduleStartSubscriberIds, new List<long>())
                .Inc(c => c.Version, 1);

            var claimResult = await _groupCallCollection.UpdateOneAsync(claimFilter, update, cancellationToken: cancellationToken);
            if (claimResult.ModifiedCount == 0)
            {
                continue;
            }

            call.ScheduleDate = null;
            call.ScheduleReminderSent = true;
            call.ScheduleStartSubscriberIds.Clear();
            call.Version++;

            try
            {
                var syntheticRequest = new RequestInfo(
                    ConnectionId: "scheduled-group-call",
                    SessionId: 0,
                    ReqMsgId: 0,
                    UserId: call.CreatorId,
                    AccessHashKeyId: 0,
                    AuthKeyId: 0,
                    PermAuthKeyId: 0,
                    RequestId: Guid.NewGuid(),
                    Layer: MyTelegramConsts.Layer,
                    Date: now);

                var sendInput = new SendMessageInput(
                    syntheticRequest,
                    call.CreatorId,
                    new Peer((PeerType)call.PeerType, call.PeerId),
                    string.Empty,
                    Random.Shared.NextInt64(),
                    sendMessageType: SendMessageType.MessageService,
                    messageType: MessageType.Text,
                    messageAction: new TMessageActionGroupCall
                    {
                        Call = GroupCallStateHelper.ToInputGroupCall(call)
                    });

                await messageAppService.SendMessageAsync([sendInput]);
                await AdminLogHelper.LogStartGroupCall(mongoDatabase, call, call.CreatorId);

                var updates = GroupCallStateHelper.Updates(
                    GroupCallStateHelper.CreateCallUpdate(call, call.CreatorId, peerHelper));
                await GroupCallStateHelper.PushUpdatesToCallSubscribersAsync(
                    objectMessageSender,
                    call,
                    updates,
                    excludeUserId: null,
                    extraUserIds: subscribers);

                startedCount++;
                logger.LogInformation(
                    "Auto-started scheduled group call {CallId} for peer {PeerType}:{PeerId} (notified {SubscriberCount} subscribers)",
                    call.CallId,
                    (PeerType)call.PeerType,
                    call.PeerId,
                    subscribers.Count);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Error notifying subscribers for auto-started group call {CallId}", call.CallId);
            }
        }

        // 2. Send a pre-start reminder push within 5 minutes of ScheduleDate for subscribers.
        var reminderFilter = Builders<GroupCallDocument>.Filter.And(
            Builders<GroupCallDocument>.Filter.Eq(c => c.Active, true),
            Builders<GroupCallDocument>.Filter.Eq(c => c.ScheduleReminderSent, false),
            Builders<GroupCallDocument>.Filter.Gt(c => c.ScheduleDate, now),
            Builders<GroupCallDocument>.Filter.Lte(c => c.ScheduleDate, now + ReminderWindowSeconds));

        var upcomingCalls = await _groupCallCollection
            .Find(reminderFilter)
            .ToListAsync(cancellationToken);

        foreach (var call in upcomingCalls)
        {
            if (cancellationToken.IsCancellationRequested || call.ScheduleStartSubscriberIds.Count == 0)
            {
                continue;
            }

            var claimReminder = await _groupCallCollection.UpdateOneAsync(
                Builders<GroupCallDocument>.Filter.And(
                    Builders<GroupCallDocument>.Filter.Eq(c => c.CallId, call.CallId),
                    Builders<GroupCallDocument>.Filter.Eq(c => c.ScheduleReminderSent, false)),
                Builders<GroupCallDocument>.Update.Set(c => c.ScheduleReminderSent, true),
                cancellationToken: cancellationToken);
            if (claimReminder.ModifiedCount == 0)
            {
                continue;
            }

            var reminderUpdates = GroupCallStateHelper.Updates(
                GroupCallStateHelper.CreateCallUpdate(call, call.CreatorId, peerHelper));
            await GroupCallStateHelper.PushUpdatesToUserIdsAsync(
                objectMessageSender,
                call.ScheduleStartSubscriberIds,
                reminderUpdates);
        }

        return startedCount;
    }
}
