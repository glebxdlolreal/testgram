using MyTelegram.Messenger.Services.Feed;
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
    IFeedSources sources)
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

        var (_, channelIds) = await sources.ResolveAsync(input.UserId, obj.FilterId, null);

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

        while (existing == null || IsNewerPosition(maxPosition, peer.PeerId, existing))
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

            var expected = filter;
            if (existing != null)
            {
                foreach (var field in new[] { "max_date", "peer_id", "max_msg_id" })
                    expected &= Builders<BsonDocument>.Filter.Eq(field, existing[field]);
            }
            try
            {
                var written = await collection.ReplaceOneAsync(expected, document,
                    new ReplaceOptions { IsUpsert = existing == null });
                if (written.MatchedCount > 0 || written.UpsertedId != null)
                {
                    existing = document;
                    break;
                }
            }
            catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                // A concurrent first read created the row.
            }
            existing = await collection.Find(filter).FirstOrDefaultAsync();
        }

        var peerId = existing["peer_id"].ToInt64();
        maxPosition = new TFeedPosition
        {
            Date = existing["max_date"].ToInt32(), Id = existing["max_msg_id"].ToInt32(),
            Peer = (PeerType)existing["peer_type"].ToInt32() switch
            {
                PeerType.Chat => new TPeerChat { ChatId = peerId },
                PeerType.Channel => new TPeerChannel { ChannelId = peerId },
                _ => new TPeerUser { UserId = peerId }
            }
        };
        var (unreadCount, unreadMutedCount) = await GetUnreadCountsAsync(input.UserId, maxPosition, channelIds);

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
        TFeedPosition readPosition, IReadOnlyCollection<long> channelIds)
    {
        if (channelIds.Count == 0)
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

        var dialogIds = channelIds.ToDictionary(id => DialogId.Create(userId, PeerType.Channel, id).Value);
        var dialogRows = await mongoDatabase.GetCollection<BsonDocument>("eventflow-dialogreadmodel")
            .Find(Builders<BsonDocument>.Filter.In("_id", dialogIds.Keys))
            .Project(Builders<BsonDocument>.Projection.Include("_id").Include("NotifySettings"))
            .ToListAsync();
        var mutedChannelIds = dialogRows
            .Where(IsMuted)
            .Select(row => row.GetValue("_id", BsonNull.Value).AsString)
            .Select(id => dialogIds[id])
            .Where(id => id > 0)
            .ToArray();
        var muted = mutedChannelIds.Length == 0
            ? 0
            : (int)Math.Min(int.MaxValue, await messages.CountDocumentsAsync(
                Builders<BsonDocument>.Filter.In("OwnerPeerId", mutedChannelIds) &
                Builders<BsonDocument>.Filter.Eq("Post", true) & afterPosition));
        return (Math.Max(0, unread - muted), muted);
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
