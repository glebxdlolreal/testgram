using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Services.Boosts;

/// <summary>
/// Groups repeated boosts by the same user to the same chat within the documented 15-second window and
/// emits <c>messageService(messageActionBoostApply)</c>:
/// <list type="bullet">
/// <item><description>Supergroups: emitted as a channel service message visible to all members with <c>from_id = sender</c>.</description></item>
/// <item><description>Broadcast channels: pushed exclusively to the boosting user with <c>from_id = sender</c>, never broadcast to subscribers.</description></item>
/// </list>
/// See https://corefork.telegram.org/api/boost
/// </summary>
public interface IBoostAnnouncementService
{
    Task EnqueueAsync(long channelId, long userId, int boosts, bool broadcast,
        CancellationToken cancellationToken = default);

    Task<int> FlushDueAsync(CancellationToken cancellationToken = default);
}

public sealed class BoostAnnouncementService(
    IMongoDatabase mongoDatabase,
    IMessageAppService messageAppService,
    IChannelAppService channelAppService,
    IUserConverterService userConverterService,
    IChatConverterService chatConverterService,
    IObjectMessageSender objectMessageSender,
    IIdGenerator idGenerator,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options,
    ILogger<BoostAnnouncementService> logger) : IBoostAnnouncementService, ITransientDependency
{
    public const string CollectionName = "boost_pending_announcements";
    private const int MaxGroupingWindowSeconds = 15;
    private const int WorkerLeaseSeconds = 30;

    private IMongoCollection<BsonDocument> Collection =>
        mongoDatabase.GetCollection<BsonDocument>(CollectionName);

    public static string DocumentId(long channelId, long userId) => $"{channelId}:{userId}";

    public async Task EnqueueAsync(long channelId, long userId, int boosts, bool broadcast,
        CancellationToken cancellationToken = default)
    {
        if (channelId <= 0 || userId <= 0 || boosts <= 0)
        {
            return;
        }

        var delaySeconds = Math.Clamp(options.CurrentValue.Boosts.ServiceMessageDelaySeconds, 0, MaxGroupingWindowSeconds);
        if (delaySeconds == 0)
        {
            await EmitAsync(channelId, userId, boosts, broadcast, cancellationToken);
            return;
        }

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var id = DocumentId(channelId, userId);

        // Atomically accumulate repeated boosts for the same (channel, user), capping the flush deadline
        // at FirstBoostAt + 15s so the spec's "max 15 seconds" guarantee always holds.
        var existing = await Collection.Find(Builders<BsonDocument>.Filter.Eq("_id", id))
            .FirstOrDefaultAsync(cancellationToken);
        var firstBoostAt = existing != null
            ? BoostDocumentReader.GetInt32(existing, "FirstBoostAt", now)
            : now;
        var flushAt = Math.Min(firstBoostAt + MaxGroupingWindowSeconds, now + delaySeconds);

        var update = Builders<BsonDocument>.Update
            .Inc("Boosts", boosts)
            .Set("Broadcast", broadcast)
            .Set("FlushAt", flushAt)
            .Set("ClaimedUntil", 0)
            .SetOnInsert("ChannelId", channelId)
            .SetOnInsert("UserId", userId)
            .SetOnInsert("FirstBoostAt", firstBoostAt);

        await Collection.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", id),
            update,
            new UpdateOptions { IsUpsert = true },
            cancellationToken);
    }

    public async Task<int> FlushDueAsync(CancellationToken cancellationToken = default)
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var flushed = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            var filter = Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Lte("FlushAt", now),
                Builders<BsonDocument>.Filter.Or(
                    Builders<BsonDocument>.Filter.Exists("ClaimedUntil", false),
                    Builders<BsonDocument>.Filter.Lte("ClaimedUntil", now)));

            var claimed = await Collection.FindOneAndUpdateAsync(
                filter,
                Builders<BsonDocument>.Update.Set("ClaimedUntil", now + WorkerLeaseSeconds),
                new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After },
                cancellationToken);

            if (claimed == null)
            {
                break;
            }

            var id = claimed["_id"];
            var channelId = BoostDocumentReader.GetInt64(claimed, "ChannelId");
            var userId = BoostDocumentReader.GetInt64(claimed, "UserId");
            var boosts = BoostDocumentReader.GetInt32(claimed, "Boosts");
            var broadcast = BoostDocumentReader.GetBool(claimed, "Broadcast");

            try
            {
                if (channelId > 0 && userId > 0 && boosts > 0)
                {
                    await EmitAsync(channelId, userId, boosts, broadcast, cancellationToken);
                    flushed++;
                }

                // Only remove if no new boosts arrived while we were emitting; otherwise subtract what we emitted.
                var deleteResult = await Collection.DeleteOneAsync(
                    Builders<BsonDocument>.Filter.And(
                        Builders<BsonDocument>.Filter.Eq("_id", id),
                        Builders<BsonDocument>.Filter.Eq("Boosts", boosts)),
                    cancellationToken);

                if (deleteResult.DeletedCount == 0)
                {
                    await Collection.UpdateOneAsync(
                        Builders<BsonDocument>.Filter.Eq("_id", id),
                        Builders<BsonDocument>.Update
                            .Inc("Boosts", -boosts)
                            .Set("ClaimedUntil", 0),
                        cancellationToken: cancellationToken);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Failed to emit grouped messageActionBoostApply for channel {ChannelId} user {UserId}",
                    channelId, userId);
                await Collection.UpdateOneAsync(
                    Builders<BsonDocument>.Filter.Eq("_id", id),
                    Builders<BsonDocument>.Update.Set("ClaimedUntil", now + 5),
                    cancellationToken: cancellationToken);
                break;
            }
        }

        return flushed;
    }

    private async Task EmitAsync(long channelId, long userId, int boosts, bool broadcast,
        CancellationToken cancellationToken)
    {
        var action = new TMessageActionBoostApply { Boosts = boosts };
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        if (!broadcast)
        {
            var requestInfo = new RequestInfo(
                ConnectionId: string.Empty,
                SessionId: 0,
                ReqMsgId: 0,
                UserId: userId,
                AccessHashKeyId: 0,
                AuthKeyId: 0,
                PermAuthKeyId: 0,
                RequestId: Guid.NewGuid(),
                Layer: Layers.LayerLatest,
                Date: now,
                DeviceType: DeviceType.Android);

            var sendInput = new SendMessageInput(
                requestInfo,
                userId,
                new Peer(PeerType.Channel, channelId),
                string.Empty,
                Random.Shared.NextInt64(),
                sendMessageType: SendMessageType.MessageService,
                messageType: MessageType.Text,
                messageAction: action);

            await messageAppService.SendMessageAsync([sendInput]);
            return;
        }

        // Broadcast channel: visible ONLY to the sender, never broadcast to other subscribers.
        // Emit updateNewChannelMessage with pts_count = 0 so the booster's client displays the
        // service message immediately without creating a channel pts gap.
        var channel = await channelAppService.GetAsync((long?)channelId);
        if (channel == null)
        {
            return;
        }

        var messageId = await idGenerator.NextIdAsync(IdType.MessageId, channelId, cancellationToken: cancellationToken);
        var messageService = new TMessageService
        {
            Id = messageId,
            Out = true,
            Post = false,
            FromId = new TPeerUser { UserId = userId },
            PeerId = new TPeerChannel { ChannelId = channelId },
            Date = now,
            Action = action
        };

        var userRequest = RequestInfo.Empty with { UserId = userId };
        var users = await userConverterService.GetUserListAsync(userRequest, [userId]);
        var chat = await chatConverterService.GetChannelAsync(
            userRequest, channelId, checkChannelMember: true, channelMemberIsLeft: null,
            layer: Layers.LayerLatest, throwIfNotFound: false);

        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateNewChannelMessage
            {
                Message = messageService,
                Pts = channel.Pts,
                PtsCount = 0
            }),
            Users = users != null ? new TVector<IUser>(users) : new TVector<IUser>(),
            Chats = chat != null ? new TVector<IChat>(chat) : new TVector<IChat>(),
            Date = now,
            Seq = 0
        };

        await objectMessageSender.PushMessageToPeerAsync(new Peer(PeerType.User, userId), updates);
    }
}
