using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.Updates;
using MyTelegram.Messenger.Services.Mentions;

namespace MyTelegram.Messenger.Services.HistoryTTL;

/// <summary>
/// Periodically finds messages whose auto-delete TTL has expired (in both private/self dialogs and
/// channels/supergroups) and deletes them through EventFlow aggregates so read models stay consistent
/// and clients receive durable <c>updateDeleteMessages</c> / <c>updateDeleteChannelMessages</c>.
/// See https://corefork.telegram.org/api/ttl
/// </summary>
public class MessageAutoDeleteService(
    IMongoDatabase database,
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IIdGenerator idGenerator,
    IPtsHelper ptsHelper,
    IObjectMessageSender objectMessageSender,
    IMentionCleanupService mentionCleanupService,
    ILogger<MessageAutoDeleteService> logger) : BackgroundService
{
    private const int BatchSize = 100;
    private readonly TimeSpan _checkInterval = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Message Auto-Delete Service started");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DeleteExpiredMessagesAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in Message Auto-Delete Service");
            }

            await Task.Delay(_checkInterval, stoppingToken);
        }

        logger.LogInformation("Message Auto-Delete Service stopped");
    }

    public async Task<int> DeleteExpiredMessagesAsync(CancellationToken cancellationToken = default)
    {
        var currentTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var totalDeleted = 0;

        totalDeleted += await DeleteExpiredPrivateDialogMessagesAsync(currentTime, cancellationToken);
        totalDeleted += await DeleteExpiredChannelMessagesAsync(currentTime, cancellationToken);

        if (totalDeleted > 0)
        {
            logger.LogInformation("Total messages auto-deleted via EventFlow: {Count}", totalDeleted);
        }

        return totalDeleted;
    }

    private async Task<int> DeleteExpiredPrivateDialogMessagesAsync(long currentTime, CancellationToken cancellationToken)
    {
        var dialogCollection = database.GetCollection<BsonDocument>("eventflow-dialogreadmodel");
        var dialogFilter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Exists("TtlPeriod"),
            Builders<BsonDocument>.Filter.Gt("TtlPeriod", 0),
            Builders<BsonDocument>.Filter.In("ToPeerType", [(int)PeerType.User, (int)PeerType.Self])
        );

        var dialogsWithTtl = await dialogCollection.Find(dialogFilter).ToListAsync(cancellationToken);
        if (dialogsWithTtl.Count == 0)
        {
            return 0;
        }

        var messageCollection = database.GetCollection<BsonDocument>("eventflow-messagereadmodel");
        var totalDeleted = 0;

        foreach (var dialog in dialogsWithTtl)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var ownerId = ReadInt64(dialog, "OwnerId");
            var peerTypeInt = ReadInt32(dialog, "ToPeerType");
            var toPeerId = ReadInt64(dialog, "ToPeerId");
            var dialogTtl = ReadInt32(dialog, "TtlPeriod");

            if (ownerId <= 0 || toPeerId <= 0 || dialogTtl <= 0)
            {
                continue;
            }

            var peerType = (PeerType)peerTypeInt;
            if (peerType is not (PeerType.User or PeerType.Self))
            {
                continue;
            }

            // Candidate messages whose Date + effective TtlPeriod <= currentTime.
            var expirationCutoff = currentTime - dialogTtl;
            var msgFilter = Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("OwnerPeerId", ownerId),
                Builders<BsonDocument>.Filter.Eq("ToPeerType", peerTypeInt),
                Builders<BsonDocument>.Filter.Eq("ToPeerId", toPeerId),
                Builders<BsonDocument>.Filter.Lte("Date", (int)Math.Min(int.MaxValue, expirationCutoff))
            );

            var candidates = await messageCollection
                .Find(msgFilter)
                .Project(Builders<BsonDocument>.Projection
                    .Include("MessageId")
                    .Include("Date")
                    .Include("TtlPeriod"))
                .Limit(BatchSize)
                .ToListAsync(cancellationToken);

            var expiredIds = new List<int>();
            foreach (var msg in candidates)
            {
                var msgId = ReadInt32(msg, "MessageId");
                var msgDate = ReadInt64(msg, "Date");
                var msgTtl = ReadNullableInt32(msg, "TtlPeriod") ?? dialogTtl;
                if (msgId > 0 && msgTtl > 0 && msgDate + msgTtl <= currentTime)
                {
                    expiredIds.Add(msgId);
                }
            }

            if (expiredIds.Count == 0)
            {
                continue;
            }

            expiredIds = expiredIds.Distinct().ToList();
            var readModels = await queryProcessor.ProcessAsync(
                new GetMessagesByOwnerAndMessageIdListQuery(ownerId, expiredIds),
                cancellationToken);
            if (readModels is { Count: > 0 })
            {
                await mentionCleanupService.OnMessagesDeletedAsync(readModels);
            }

            var deletedIds = new List<int>(expiredIds.Count);
            foreach (var msgId in expiredIds)
            {
                try
                {
                    var reqInfo = RequestInfo.Empty with { RequestId = Guid.NewGuid(), UserId = ownerId };
                    await commandBus.PublishAsync(
                        new DeleteMessageCommand(MessageId.Create(ownerId, msgId), reqInfo),
                        cancellationToken);
                    deletedIds.Add(msgId);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Skipping auto-delete of message {MessageId} for owner {OwnerId}", msgId, ownerId);
                }
            }

            if (deletedIds.Count == 0)
            {
                continue;
            }

            var newTopMessageId = await queryProcessor.ProcessAsync(
                new GetTopMessageIdQuery(ownerId, deletedIds, toPeerId),
                cancellationToken);
            await commandBus.PublishAsync(
                new UpdateDialogTopMessageIdCommand(DialogId.Create(ownerId, peerType, toPeerId), newTopMessageId),
                cancellationToken);

            var pts = await idGenerator.NextIdAsync(IdType.Pts, ownerId, deletedIds.Count, cancellationToken);
            var globalSeqNo = await idGenerator.NextLongIdAsync(IdType.GlobalSeqNo, cancellationToken: cancellationToken);
            await ptsHelper.IncrementPtsAsync(ownerId, pts, deletedIds.Count);

            var deleteUpdate = new TUpdateDeleteMessages
            {
                Messages = new TVector<int>(deletedIds),
                Pts = pts,
                PtsCount = deletedIds.Count
            };

            var now = (int)currentTime;
            await commandBus.PublishAsync(new CreateUpdatesCommand(
                UpdatesId.New,
                ownerId,
                excludeAuthKeyId: null,
                excludeUserId: null,
                onlySendToUserId: ownerId,
                onlySendToThisAuthKeyId: null,
                UpdatesType.Updates,
                pts,
                deletedIds[0],
                now,
                globalSeqNo,
                [deleteUpdate],
                users: null,
                chats: null), cancellationToken);

            await commandBus.PublishAsync(new UpdatePtsCommand(
                PtsId.Create(ownerId),
                ownerId,
                0,
                pts,
                globalSeqNo,
                0,
                deletedIds[0]), cancellationToken);

            var updates = new TUpdates
            {
                Updates = new TVector<IUpdate>(deleteUpdate),
                Users = new TVector<IUser>(),
                Chats = new TVector<IChat>(),
                Date = now,
                Seq = 0
            };

            await objectMessageSender.PushMessageToPeerAsync(
                new Peer(PeerType.User, ownerId),
                updates,
                pts: pts,
                globalSeqNo: globalSeqNo);

            totalDeleted += deletedIds.Count;
        }

        return totalDeleted;
    }

    private async Task<int> DeleteExpiredChannelMessagesAsync(long currentTime, CancellationToken cancellationToken)
    {
        var channelFullCollection = database.GetCollection<BsonDocument>("eventflow-channelfullreadmodel");
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Exists("TtlPeriod"),
            Builders<BsonDocument>.Filter.Gt("TtlPeriod", 0)
        );

        var channelsWithTtl = await channelFullCollection.Find(filter).ToListAsync(cancellationToken);
        if (channelsWithTtl.Count == 0)
        {
            return 0;
        }

        var messageCollection = database.GetCollection<BsonDocument>("eventflow-messagereadmodel");
        var totalDeleted = 0;

        foreach (var channelFull in channelsWithTtl)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var channelId = ReadInt64(channelFull, "ChannelId");
            var channelTtl = ReadInt32(channelFull, "TtlPeriod");
            if (channelId <= 0 || channelTtl <= 0)
            {
                continue;
            }

            var expirationCutoff = currentTime - channelTtl;
            // MessageId > 1 preserves the initial channel creation service message.
            var msgFilter = Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("OwnerPeerId", channelId),
                Builders<BsonDocument>.Filter.Gt("MessageId", 1),
                Builders<BsonDocument>.Filter.Lte("Date", (int)Math.Min(int.MaxValue, expirationCutoff))
            );

            var candidates = await messageCollection
                .Find(msgFilter)
                .Project(Builders<BsonDocument>.Projection
                    .Include("MessageId")
                    .Include("Date")
                    .Include("TtlPeriod"))
                .Limit(BatchSize)
                .ToListAsync(cancellationToken);

            var expiredIds = new List<int>();
            foreach (var msg in candidates)
            {
                var msgId = ReadInt32(msg, "MessageId");
                var msgDate = ReadInt64(msg, "Date");
                var msgTtl = ReadNullableInt32(msg, "TtlPeriod") ?? channelTtl;
                if (msgId > 1 && msgTtl > 0 && msgDate + msgTtl <= currentTime)
                {
                    expiredIds.Add(msgId);
                }
            }

            if (expiredIds.Count == 0)
            {
                continue;
            }

            expiredIds = expiredIds.Distinct().ToList();
            var readModels = await queryProcessor.ProcessAsync(
                new GetMessagesByOwnerAndMessageIdListQuery(channelId, expiredIds),
                cancellationToken);
            if (readModels is { Count: > 0 })
            {
                await mentionCleanupService.OnMessagesDeletedAsync(readModels);
            }

            var deletedIds = new List<int>(expiredIds.Count);
            foreach (var msgId in expiredIds)
            {
                try
                {
                    var reqInfo = RequestInfo.Empty with { RequestId = Guid.NewGuid(), UserId = channelId };
                    await commandBus.PublishAsync(
                        new DeleteChannelMessageCommand(MessageId.Create(channelId, msgId), reqInfo),
                        cancellationToken);
                    deletedIds.Add(msgId);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Skipping auto-delete of channel message {MessageId} in channel {ChannelId}", msgId, channelId);
                }
            }

            if (deletedIds.Count == 0)
            {
                continue;
            }

            var newTopMessageId = await queryProcessor.ProcessAsync(
                new GetTopMessageIdQuery(channelId, deletedIds),
                cancellationToken);
            await commandBus.PublishAsync(
                new UpdateChannelTopMessageIdCommand(ChannelId.Create(channelId), newTopMessageId),
                cancellationToken);

            var pts = await idGenerator.NextIdAsync(IdType.Pts, channelId, deletedIds.Count, cancellationToken);
            var globalSeqNo = await idGenerator.NextLongIdAsync(IdType.GlobalSeqNo, cancellationToken: cancellationToken);
            await ptsHelper.IncrementPtsAsync(channelId, pts, deletedIds.Count);

            var deleteUpdate = new TUpdateDeleteChannelMessages
            {
                ChannelId = channelId,
                Messages = new TVector<int>(deletedIds),
                Pts = pts,
                PtsCount = deletedIds.Count
            };

            var now = (int)currentTime;
            await commandBus.PublishAsync(new CreateUpdatesCommand(
                UpdatesId.New,
                channelId,
                excludeAuthKeyId: null,
                excludeUserId: null,
                onlySendToUserId: null,
                onlySendToThisAuthKeyId: null,
                UpdatesType.Updates,
                pts,
                deletedIds[0],
                now,
                globalSeqNo,
                [deleteUpdate],
                users: null,
                chats: [channelId]), cancellationToken);

            await commandBus.PublishAsync(new UpdatePtsCommand(
                PtsId.Create(channelId),
                channelId,
                0,
                pts,
                globalSeqNo,
                0,
                deletedIds[0]), cancellationToken);

            var updates = new TUpdates
            {
                Updates = new TVector<IUpdate>(deleteUpdate),
                Users = new TVector<IUser>(),
                Chats = new TVector<IChat>(),
                Date = now,
                Seq = 0
            };

            await objectMessageSender.PushMessageToPeerAsync(
                new Peer(PeerType.Channel, channelId),
                updates,
                pts: pts,
                globalSeqNo: globalSeqNo);

            totalDeleted += deletedIds.Count;
        }

        return totalDeleted;
    }

    private static long ReadInt64(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var val) || val.IsBsonNull)
        {
            return 0;
        }

        return val.BsonType switch
        {
            BsonType.Int64 => val.AsInt64,
            BsonType.Int32 => val.AsInt32,
            BsonType.Double => (long)val.AsDouble,
            _ => 0
        };
    }

    private static int ReadInt32(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var val) || val.IsBsonNull)
        {
            return 0;
        }

        return val.BsonType switch
        {
            BsonType.Int32 => val.AsInt32,
            BsonType.Int64 => (int)val.AsInt64,
            BsonType.Double => (int)val.AsDouble,
            _ => 0
        };
    }

    private static int? ReadNullableInt32(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var val) || val.IsBsonNull)
        {
            return null;
        }

        return ReadInt32(doc, field);
    }
}
