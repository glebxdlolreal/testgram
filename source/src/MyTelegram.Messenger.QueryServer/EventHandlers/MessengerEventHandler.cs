using System.Collections.Concurrent;
using MyTelegram.Schema;
using MyTelegram.Schema.Extensions;
using MyTelegram.Schema.Upload;
using MyTelegram.Messenger.Services.Phone;

namespace MyTelegram.Messenger.QueryServer.EventHandlers;

public class MessengerEventHandler(
    IMessageQueueProcessor<MessengerQueryDataReceivedEvent> processor,
    MessengerQueryDataProcessor queryDataProcessor,
    IFileDownloadLaneRouter fileDownloadLaneRouter,
    IUserAccessHashKeyCache userAccessHashKeyCache,
    IPushOnlineFilter pushOnlineFilter,
    IEventBus eventBus,
    ILogger<MessengerEventHandler> logger)
    :
        IEventHandler<MessengerQueryDataReceivedEvent>,
        IEventHandler<StickerDataReceivedEvent>,
        IEventHandler<DownloadDataReceivedEvent>,
        IEventHandler<UploadDataReceivedEvent>,
        ITransientDependency
{
    private const uint InputGroupCallStreamConstructorId = 0x0598a92a;
    private const uint InputTakeoutFileLocationConstructorId = 0x29be5899;
    private const uint GetGroupCallStreamChannelsConstructorId = 0x1ab21940;
    private const uint GetFileHashesConstructorId = 0x9156982a;
    private const uint GetCdnFileHashesConstructorId = 0x91dc3f31;
    private const uint ReuploadCdnFileConstructorId = 0x9b2754a8;
    private const uint GetWebFileConstructorId = 0x24e6818d;
    private const uint GetCdnFileConstructorId = 0x395f69da;
    // RPCs that mutate EventFlow aggregates or allocate Pts via SendMessageAsync, whose constructor
    // IDs are not in the closed session-server command routing table, must be forwarded to CommandServer
    // so aggregate events flow through CommandServer -> RabbitMQ -> QueryServer consistently.
    private const uint DeleteSavedHistoryConstructorId = 0x4dc5085f;
    private const uint SuggestBirthdayConstructorId = 0xfc533372;
    private const uint UpdateContactNoteConstructorId = 0x139f63fb;
    private const uint AccountSetMainProfileTabConstructorId = 0x5dee78b0;
    private const uint ChannelsSetMainProfileTabConstructorId = 0x3583fcb1;
    private const uint ChannelsRestrictSponsoredMessagesConstructorId = 0x9ae91519;
    private const uint ChannelsSetBoostsToUnblockRestrictionsConstructorId = 0xad399cee;
    private const uint ChannelsSetEmojiStickersConstructorId = 0x3cd930b7;
    private const uint MessagesEditFactCheckConstructorId = 0x0589ee75;
    private const uint MessagesDeleteFactCheckConstructorId = 0xd1da940c;
    private const uint ContactsResetSavedConstructorId = 0x879537f1;
    private const uint AccountSetContactSignUpNotificationConstructorId = 0xcff43f61;
    private const uint ContactsSetBlockedConstructorId = 0x94c65c76;
    private const uint ContactsBlockFromRepliesConstructorId = 0x29a8962c;
    private const uint MessagesEditChatCreatorConstructorId = 0xf743b857;
    private const uint ChannelsEditCreatorConstructorId = 0x8f38cd1f;
    private const uint ChannelsConvertToGigagroupConstructorId = 0x0b290c69;
    private const uint ChannelsToggleViewForumAsMessagesConstructorId = 0x9738bb15;
    private const uint ChannelsCreateForumTopicConstructorId = 0xf40c0224;
    private const uint MessagesCreateForumTopicConstructorId = 0x2f98c3d5;
    private const uint ChannelsDeleteTopicHistoryConstructorId = 0x34435f2d;
    private const uint MessagesDeleteTopicHistoryConstructorId = 0xd2816f10;
    private const uint AccountToggleNoPaidMessagesExceptionConstructorId = 0xfe2eda76;

    private static bool ShouldForwardToCommandServer(uint objectId) => objectId is
        DeleteSavedHistoryConstructorId
        or SuggestBirthdayConstructorId
        or UpdateContactNoteConstructorId
        or AccountSetMainProfileTabConstructorId
        or ChannelsSetMainProfileTabConstructorId
        or ChannelsRestrictSponsoredMessagesConstructorId
        or ChannelsSetBoostsToUnblockRestrictionsConstructorId
        or ChannelsSetEmojiStickersConstructorId
        or MessagesEditFactCheckConstructorId
        or MessagesDeleteFactCheckConstructorId
        or ContactsResetSavedConstructorId
        or AccountSetContactSignUpNotificationConstructorId
        or ContactsSetBlockedConstructorId
        or ContactsBlockFromRepliesConstructorId
        or MessagesEditChatCreatorConstructorId
        or ChannelsEditCreatorConstructorId
        or ChannelsConvertToGigagroupConstructorId
        or ChannelsToggleViewForumAsMessagesConstructorId
        or ChannelsCreateForumTopicConstructorId
        or MessagesCreateForumTopicConstructorId
        or ChannelsDeleteTopicHistoryConstructorId
        or MessagesDeleteTopicHistoryConstructorId
        or AccountToggleNoPaidMessagesExceptionConstructorId;

    private const long PushOnlineRefreshIntervalMs = 30_000;
    private static readonly ConcurrentDictionary<long, long> LastOnlineMarkTicks = new();

    public async Task HandleEventAsync(MessengerQueryDataReceivedEvent eventData)
    {
        if (ShouldForwardToCommandServer(eventData.ObjectId))
        {
            _ = RememberAccessHashKeySafeAsync(eventData.UserId, eventData.AccessHashKeyId);
            if (eventData.UserId != 0 && eventData.PermAuthKeyId != 0)
            {
                RefreshPushOnlineThrottled(eventData.PermAuthKeyId);
            }

            await eventBus.PublishAsync(new MessengerCommandDataReceivedEvent(
                eventData.ConnectionId,
                eventData.ConnectionType,
                eventData.RequestId,
                eventData.ObjectId,
                eventData.UserId,
                eventData.ReqMsgId,
                eventData.SeqNumber,
                eventData.AuthKeyId,
                eventData.PermAuthKeyId,
                eventData.Data,
                eventData.Layer,
                eventData.Date,
                eventData.DeviceType,
                eventData.ClientIp,
                eventData.SessionId,
                eventData.AccessHashKeyId,
                eventData.InvokeAfterMsgId,
                eventData.DcId,
                eventData.TakeoutId));
            return;
        }

        // Enqueue immediately before background Redis bookkeeping so FIFO ordering is preserved.
        processor.Enqueue(eventData, eventData.PermAuthKeyId);
        _ = RememberAccessHashKeySafeAsync(eventData.UserId, eventData.AccessHashKeyId);
        if (eventData.UserId != 0 && eventData.PermAuthKeyId != 0)
        {
            RefreshPushOnlineThrottled(eventData.PermAuthKeyId);
        }
    }

    private async Task RememberAccessHashKeySafeAsync(long userId, long accessHashKeyId)
    {
        try
        {
            await userAccessHashKeyCache.RememberAsync(userId, accessHashKeyId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to cache accessHashKeyId for userId={UserId}", userId);
        }
    }

    private void RefreshPushOnlineThrottled(long permAuthKeyId)
    {
        var now = Environment.TickCount64;
        if (LastOnlineMarkTicks.TryGetValue(permAuthKeyId, out var prev) &&
            now - prev < PushOnlineRefreshIntervalMs)
        {
            return;
        }

        LastOnlineMarkTicks[permAuthKeyId] = now;
        if (LastOnlineMarkTicks.Count > 50_000)
        {
            LastOnlineMarkTicks.Clear();
        }

        _ = MarkOnlineSafeAsync(permAuthKeyId);
    }

    private async Task MarkOnlineSafeAsync(long permAuthKeyId)
    {
        try
        {
            await pushOnlineFilter.MarkOnlineAsync(permAuthKeyId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to refresh online marker for permAuthKeyId={PermAuthKeyId}", permAuthKeyId);
        }
    }

    public async Task HandleEventAsync(StickerDataReceivedEvent eventData)
    {
        await userAccessHashKeyCache.RememberAsync(eventData.UserId, eventData.AccessHashKeyId);
        if (await TryHandleStickerLaneGetFileAsync(eventData))
        {
            return;
        }

        processor.Enqueue(
            new MessengerQueryDataReceivedEvent(eventData.ConnectionId, eventData.ConnectionType, eventData.RequestId, eventData.ObjectId,
                eventData.UserId, eventData.ReqMsgId, eventData.SeqNumber, eventData.AuthKeyId, eventData.PermAuthKeyId,
                eventData.Data, eventData.Layer, eventData.Date, eventData.DeviceType, eventData.ClientIp, eventData.SessionId, eventData.AccessHashKeyId,
                eventData.InvokeAfterMsgId, eventData.DcId, eventData.TakeoutId),
            eventData.AuthKeyId);
    }

    public async Task HandleEventAsync(UploadDataReceivedEvent eventData)
    {
        await userAccessHashKeyCache.RememberAsync(eventData.UserId, eventData.AccessHashKeyId);
        if (TryRerouteGetCustomEmojiDocuments(eventData))
        {
            return;
        }

        if (await TryRerouteGroupCallStreamFileAsync(eventData, "upload lane"))
        {
            return;
        }

        await fileDownloadLaneRouter.ForwardAsync(eventData);
    }

    public async Task HandleEventAsync(DownloadDataReceivedEvent eventData)
    {
        await userAccessHashKeyCache.RememberAsync(eventData.UserId, eventData.AccessHashKeyId);
        if (TryRerouteGetCustomEmojiDocuments(eventData))
        {
            return;
        }

        if (await TryRerouteGroupCallStreamFileAsync(eventData, "download lane"))
        {
            return;
        }

        await fileDownloadLaneRouter.ForwardAsync(eventData);
    }

    private bool TryRerouteGetCustomEmojiDocuments(DataReceivedEvent eventData)
    {
        // messages.getCustomEmojiDocuments (0xd9ab0f54) is a messages.* RPC,
        // but older routing tables send it through file-server lanes.
        if (eventData.ObjectId != 0xd9ab0f54)
        {
            return false;
        }

        processor.Enqueue(
            new MessengerQueryDataReceivedEvent(eventData.ConnectionId, eventData.ConnectionType, eventData.RequestId, eventData.ObjectId,
                eventData.UserId, eventData.ReqMsgId, eventData.SeqNumber, eventData.AuthKeyId, eventData.PermAuthKeyId,
                eventData.Data, eventData.Layer, eventData.Date, eventData.DeviceType, eventData.ClientIp, eventData.SessionId, eventData.AccessHashKeyId,
                eventData.InvokeAfterMsgId, eventData.DcId, eventData.TakeoutId),
            eventData.AuthKeyId);
        return true;
    }

    private async Task<bool> TryRerouteGroupCallStreamFileAsync(DataReceivedEvent eventData, string sourceLane)
    {
        if (eventData.ObjectId is GetGroupCallStreamChannelsConstructorId or GetFileHashesConstructorId
            or GetCdnFileHashesConstructorId
            or ReuploadCdnFileConstructorId
            or GetWebFileConstructorId
            or GetCdnFileConstructorId)
        {
            logger.LogDebug(
                "Rerouting upload RPC 0x{ObjectId:x8} from {SourceLane} to messenger query lane, reqMsgId: {ReqMsgId}",
                eventData.ObjectId,
                sourceLane,
                eventData.ReqMsgId);
            await ProcessGroupCallStreamGetFileAsync(eventData);
            return true;
        }

        if (!IsGetFileObjectId(eventData.ObjectId))
        {
            return false;
        }

        if (!IsGroupCallStreamGetFile(eventData))
        {
            return false;
        }

        logger.LogInformation(
            "Rerouting upload.getFile inputGroupCallStream from {SourceLane} to messenger query lane, reqMsgId: {ReqMsgId}",
            sourceLane,
            eventData.ReqMsgId);
        await ProcessGroupCallStreamGetFileAsync(eventData);
        return true;
    }

    private async Task<bool> TryHandleStickerLaneGetFileAsync(StickerDataReceivedEvent eventData)
    {
        if (!IsGetFileObjectId(eventData.ObjectId))
        {
            return false;
        }

        if (IsGroupCallStreamGetFile(eventData))
        {
            logger.LogInformation(
                "Rerouting upload.getFile inputGroupCallStream from sticker lane to messenger query lane, reqMsgId: {ReqMsgId}",
                eventData.ReqMsgId);
            await ProcessGroupCallStreamGetFileAsync(eventData);
            return true;
        }

        await fileDownloadLaneRouter.ForwardAsync(new UploadDataReceivedEvent(
            eventData.ConnectionId,
            eventData.ConnectionType,
            eventData.RequestId,
            eventData.ObjectId,
            eventData.UserId,
            eventData.ReqMsgId,
            eventData.SeqNumber,
            eventData.AuthKeyId,
            eventData.PermAuthKeyId,
            eventData.Data,
            eventData.Layer,
            eventData.Date,
            eventData.DeviceType,
            eventData.ClientIp,
            eventData.SessionId,
            eventData.AccessHashKeyId,
            eventData.InvokeAfterMsgId,
            eventData.DcId,
            eventData.TakeoutId));
        return true;
    }

    private Task ProcessGroupCallStreamGetFileAsync(DataReceivedEvent eventData)
    {
        return queryDataProcessor.ProcessAsync(
            new MessengerQueryDataReceivedEvent(eventData.ConnectionId, eventData.ConnectionType, eventData.RequestId, eventData.ObjectId,
                eventData.UserId, eventData.ReqMsgId, eventData.SeqNumber, eventData.AuthKeyId, eventData.PermAuthKeyId,
                eventData.Data, eventData.Layer, eventData.Date, eventData.DeviceType, eventData.ClientIp, eventData.SessionId, eventData.AccessHashKeyId,
                eventData.InvokeAfterMsgId, eventData.DcId, eventData.TakeoutId));
    }

    private bool IsGroupCallStreamGetFile(DataReceivedEvent eventData)
    {
        try
        {
            if (eventData.Data.ToTObject<IObject>() is RequestGetFile { Location: TInputGroupCallStream or TInputTakeoutFileLocation })
            {
                return true;
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Failed to parse upload.getFile while checking messenger reroute, reqMsgId: {ReqMsgId}",
                eventData.ReqMsgId);
        }

        return ContainsConstructorId(eventData.Data.Span, InputGroupCallStreamConstructorId) ||
               ContainsConstructorId(eventData.Data.Span, InputTakeoutFileLocationConstructorId);
    }

    private static bool IsGetFileObjectId(uint objectId)
    {
        return objectId is ObjectIdConsts.GetFileObjectId or ObjectIdConsts.GetFileObjectIdLayer143;
    }

    private static bool ContainsConstructorId(ReadOnlySpan<byte> data, uint constructorId)
    {
        var bytes = BitConverter.GetBytes(constructorId);
        for (var i = 0; i <= data.Length - bytes.Length; i++)
        {
            if (data.Slice(i, bytes.Length).SequenceEqual(bytes))
            {
                return true;
            }
        }

        return false;
    }
}
