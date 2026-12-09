using MongoDB.Driver;
using MyTelegram.Messenger.Services.Phone;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Phone;
/// <summary>
/// Start or stop recording a group call: the recorded audio and video streams will be automatically sent to <code>Saved messages</code> (the chat with ourselves).
/// Possible errors
/// Code Type Description
/// 403 GROUPCALL_FORBIDDEN The group call has already ended.
/// 400 GROUPCALL_INVALID The specified group call is invalid.
/// 400 GROUPCALL_NOT_MODIFIED Group call settings weren't modified.
/// <para><c>See <a href="https://corefork.telegram.org/method/phone.toggleGroupCallRecord"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ToggleGroupCallRecordHandler(
    IMongoDatabase mongoDatabase,
    IAccessHashHelper2 accessHashHelper2,
    IPeerHelper peerHelper,
    IObjectMessageSender objectMessageSender,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IGroupCallMediaServer mediaServer,
    IGroupCallRecordingPublisher? recordingPublisher = null,
    ILogger<ToggleGroupCallRecordHandler>? logger = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Phone.RequestToggleGroupCallRecord, MyTelegram.Schema.IUpdates>
{
    private readonly IMongoCollection<GroupCallDocument> _groupCallCollection =
        mongoDatabase.GetCollection<GroupCallDocument>("group_calls");

    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Phone.RequestToggleGroupCallRecord obj)
    {
        var filter = GroupCallStateHelper.Filter(obj.Call, input, accessHashHelper2);
        var groupCall = await _groupCallCollection.Find(filter).FirstOrDefaultAsync();
        if (groupCall == null)
        {
            RpcErrors.RpcErrors400.GroupcallInvalid.ThrowRpcError();
            return null!;
        }

        if (!groupCall.Active)
        {
            RpcErrors.RpcErrors403.GroupcallForbidden.ThrowRpcError();
            return null!;
        }

        await GroupCallStateHelper.EnsureCanManageCallAsync(
            groupCall,
            input.UserId,
            channelAdminRightsChecker,
            RpcErrors.RpcErrors403.GroupcallForbidden);

        var recordingActive = groupCall.RecordStartDate.HasValue;
        if (recordingActive == obj.Start)
        {
            RpcErrors.RpcErrors400.GroupcallNotModified.ThrowRpcError();
            return null!;
        }

        string? stoppedRecordingId = null;
        long? recordAdminUserId = null;
        string? stoppedTitle = null;
        bool stoppedVideo = false;
        int? stoppedStartDate = null;

        if (obj.Start)
        {
            GroupCallRecordingStartResult? startResult = null;
            if (!groupCall.RtmpStream && mediaServer.IsConfigured)
            {
                startResult = await mediaServer.StartRecordingAsync(
                    groupCall.CallId,
                    obj.Title,
                    obj.Video,
                    obj.VideoPortrait == true);
            }

            groupCall.RecordStartDate = GroupCallStateHelper.CurrentDate();
            groupCall.RecordVideoActive = obj.Video;
            groupCall.RecordTitle = obj.Title;
            groupCall.RecordAdminUserId = input.UserId;
            groupCall.ActiveRecordingId = startResult?.RecordingId;
        }
        else
        {
            stoppedRecordingId = groupCall.ActiveRecordingId;
            recordAdminUserId = groupCall.RecordAdminUserId ?? input.UserId;
            stoppedTitle = groupCall.RecordTitle;
            stoppedVideo = groupCall.RecordVideoActive;
            stoppedStartDate = groupCall.RecordStartDate;

            groupCall.RecordStartDate = null;
            groupCall.RecordVideoActive = false;
            groupCall.RecordTitle = null;
            groupCall.RecordAdminUserId = null;
            groupCall.ActiveRecordingId = null;
        }

        await _groupCallCollection.ReplaceOneAsync(filter, groupCall);

        if (!obj.Start && !groupCall.RtmpStream && mediaServer.IsConfigured)
        {
            try
            {
                var stopResult = await mediaServer.StopRecordingAsync(groupCall.CallId);
                if (recordingPublisher != null && (stopResult != null || !string.IsNullOrWhiteSpace(stoppedRecordingId)))
                {
                    await recordingPublisher.PublishRecordingToSavedMessagesAsync(
                        input,
                        groupCall,
                        recordAdminUserId ?? input.UserId,
                        stoppedRecordingId,
                        stoppedTitle,
                        stoppedVideo,
                        stoppedStartDate,
                        stopResult);
                }
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Failed to finalize and deliver recording for group call {CallId}", groupCall.CallId);
            }
        }

        var updates = GroupCallStateHelper.Updates(GroupCallStateHelper.CreateCallUpdate(groupCall, input.UserId, peerHelper));
        await GroupCallStateHelper.PushUpdatesToCallSubscribersAsync(
            objectMessageSender,
            groupCall,
            updates,
            input.UserId);
        return updates;
    }
}
