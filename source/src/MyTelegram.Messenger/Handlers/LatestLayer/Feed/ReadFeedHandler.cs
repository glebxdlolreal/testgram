using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Feed;

/// <summary>
/// Marks feed items up to the given <see cref="TFeedPosition"/> as read for a filter and syncs the read position to the user's other sessions.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 FILTER_ID_INVALID The specified filter ID is invalid.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/feed.readFeed" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ReadFeedHandler(
    IChannelAppService channelAppService,
    IMongoDatabase mongoDatabase,
    IObjectMessageSender objectMessageSender,
    IQueryProcessor? queryProcessor = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Feed.RequestReadFeed, MyTelegram.Schema.IUpdates>
{
    public const string CollectionName = "feed_read_positions";

    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Feed.RequestReadFeed obj)
    {
        if (obj.FilterId < 0)
        {
            RpcErrors.RpcErrors400.FilterIdInvalid.ThrowRpcError();
        }

        if (obj.FilterId > 0 && queryProcessor != null &&
            await queryProcessor.ProcessAsync(new GetDialogFilterByIdQuery(input.UserId, obj.FilterId)) == null)
        {
            RpcErrors.RpcErrors400.FilterIdInvalid.ThrowRpcError();
        }

        if (obj.MaxPosition is not TFeedPosition maxPosition || maxPosition.Id < 0 || maxPosition.Peer == null)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            return null!;
        }

        Peer peer;
        switch (maxPosition.Peer)
        {
            case TPeerChannel peerChannel when peerChannel.ChannelId > 0:
                peer = new Peer(PeerType.Channel, peerChannel.ChannelId);
                break;
            case TPeerChat peerChat when peerChat.ChatId > 0:
                peer = new Peer(PeerType.Chat, peerChat.ChatId);
                break;
            case TPeerUser peerUser when peerUser.UserId > 0:
                peer = new Peer(peerUser.UserId == input.UserId ? PeerType.Self : PeerType.User, peerUser.UserId);
                break;
            default:
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                return null!;
        }

        if (peer.PeerType == PeerType.Channel)
        {
            var channel = await channelAppService.GetAsync((long?)peer.PeerId);
            if (channel == null || channel.IsDeleted)
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }

            if (await channelAppService.SendRpcErrorIfNoReadAccessAsync(input, channel!))
            {
                return null!;
            }
        }

        var collection = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        var docId = $"{input.UserId}:{obj.FilterId}";
        var filter = Builders<BsonDocument>.Filter.Eq("_id", docId);
        var existing = await collection.Find(filter).FirstOrDefaultAsync();

        var shouldUpdate = existing == null || IsNewerPosition(maxPosition, peer.PeerId, existing);
        if (shouldUpdate)
        {
            var document = new BsonDocument
            {
                ["_id"] = docId,
                ["user_id"] = input.UserId,
                ["filter_id"] = obj.FilterId,
                ["max_date"] = maxPosition.Date,
                ["peer_type"] = (int)peer.PeerType,
                ["peer_id"] = peer.PeerId,
                ["max_msg_id"] = maxPosition.Id,
                ["updated_at"] = DateTime.UtcNow
            };

            await collection.ReplaceOneAsync(filter, document, new ReplaceOptions { IsUpsert = true });
        }

        var (unreadCount, unreadMutedCount) = await GetUnreadCountsAsync(input.UserId, maxPosition);

        // UnreadCount and UnreadMutedCount share flag bit 0 in TUpdateReadFeed and must be populated together.
        var update = new TUpdateReadFeed
        {
            FilterId = obj.FilterId,
            MaxPosition = maxPosition,
            UnreadCount = unreadCount,
            UnreadMutedCount = unreadMutedCount
        };

        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate> { update },
            Chats = new TVector<IChat>(),
            Users = new TVector<IUser>(),
            Date = CurrentDate,
            Seq = 0
        };

        await objectMessageSender.PushMessageToPeerAsync(
            input.UserId.ToUserPeer(),
            updates,
            excludeAuthKeyId: input.PermAuthKeyId);

        return updates;
    }

    private async Task<(int UnreadCount, int UnreadMutedCount)> GetUnreadCountsAsync(
        long userId,
        TFeedPosition readPosition)
    {
        var newsCollection = mongoDatabase.GetCollection<BsonDocument>("user_channel_news");
        var newsRows = await newsCollection
            .Find(Builders<BsonDocument>.Filter.Eq("user_id", userId) &
                  Builders<BsonDocument>.Filter.Eq("in_news", true))
            .Project(Builders<BsonDocument>.Projection.Include("channel_id"))
            .ToListAsync();
        var channelIds = newsRows
            .Where(row => row.TryGetValue("channel_id", out var value) && value.IsNumeric)
            .Select(row => ReadInt64(row, "channel_id"))
            .Where(id => id > 0)
            .Distinct()
            .ToArray();
        if (channelIds.Length == 0)
        {
            return (0, 0);
        }

        var afterPosition = Builders<BsonDocument>.Filter.Gt("Date", readPosition.Date) |
            (Builders<BsonDocument>.Filter.Eq("Date", readPosition.Date) &
             (Builders<BsonDocument>.Filter.Gt("OwnerPeerId", readPosition.Peer switch
              {
                  TPeerChannel channel => channel.ChannelId,
                  TPeerChat chat => chat.ChatId,
                  TPeerUser user => user.UserId,
                  _ => 0
              }) |
              (Builders<BsonDocument>.Filter.Eq("OwnerPeerId", readPosition.Peer switch
               {
                   TPeerChannel channel => channel.ChannelId,
                   TPeerChat chat => chat.ChatId,
                   TPeerUser user => user.UserId,
                   _ => 0
               }) & Builders<BsonDocument>.Filter.Gt("MessageId", readPosition.Id))));
        var messages = mongoDatabase.GetCollection<BsonDocument>("eventflow-messagereadmodel");
        var unreadFilter = Builders<BsonDocument>.Filter.In("OwnerPeerId", channelIds) &
                           Builders<BsonDocument>.Filter.Eq("Post", true) & afterPosition;
        var unread = (int)Math.Min(int.MaxValue, await messages.CountDocumentsAsync(unreadFilter));

        var dialogIds = channelIds
            .Select(channelId => DialogId.Create(userId, PeerType.Channel, channelId).Value)
            .ToArray();
        var dialogRows = await mongoDatabase.GetCollection<BsonDocument>("eventflow-dialogreadmodel")
            .Find(Builders<BsonDocument>.Filter.In("_id", dialogIds))
            .Project(Builders<BsonDocument>.Projection.Include("_id").Include("NotifySettings"))
            .ToListAsync();
        var mutedChannelIds = dialogRows
            .Where(IsMuted)
            .Select(row => row.GetValue("_id", BsonNull.Value).AsString)
            .Select(id => channelIds.FirstOrDefault(channelId =>
                DialogId.Create(userId, PeerType.Channel, channelId).Value == id))
            .Where(id => id > 0)
            .ToArray();
        var muted = mutedChannelIds.Length == 0
            ? 0
            : (int)Math.Min(int.MaxValue, await messages.CountDocumentsAsync(
                Builders<BsonDocument>.Filter.In("OwnerPeerId", mutedChannelIds) &
                Builders<BsonDocument>.Filter.Eq("Post", true) & afterPosition));
        return (unread, muted);
    }

    private static bool IsMuted(BsonDocument row)
    {
        if (!row.TryGetValue("NotifySettings", out var settings) || settings is not BsonDocument notify)
        {
            return false;
        }

        var muteUntil = notify.GetValue("MuteUntil", notify.GetValue("muteUntil", BsonNull.Value));
        if (!muteUntil.IsNumeric)
        {
            return false;
        }

        return muteUntil.ToInt64() > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    private static bool IsNewerPosition(TFeedPosition candidate, long peerId, BsonDocument existing)
    {
        var existingDate = ReadInt64(existing, "max_date");
        if (candidate.Date != existingDate)
        {
            return candidate.Date > existingDate;
        }

        var existingPeerId = ReadInt64(existing, "peer_id");
        if (peerId != existingPeerId)
        {
            return peerId > existingPeerId;
        }

        var existingMsgId = ReadInt64(existing, "max_msg_id");
        return candidate.Id > existingMsgId;
    }

    private static long ReadInt64(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var value) || value.IsBsonNull)
        {
            return 0;
        }

        return value.BsonType switch
        {
            BsonType.Int64 => value.AsInt64,
            BsonType.Int32 => value.AsInt32,
            BsonType.Double => (long)value.AsDouble,
            _ => 0
        };
    }
}
