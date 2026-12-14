using MongoDB.Driver;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Interfaces;

namespace MyTelegram.Messenger.QueryServer.Services;

public sealed class ChannelWatchNotifier(IMongoDatabase database, IChannelAppService channels,
    IObjectMessageSender sender) : ITransientDependency
{
    // Only short-lived non-member subscriptions. The session server retains normal channel fan-out.
    public async Task NotifyAsync(LayeredPushMessageCreatedIntegrationEvent update)
    {
        if (update.PeerType != PeerType.Channel || update.OnlySendToUserId != null ||
            update.OnlySendToThisAuthKeyId != null || update.Pts <= 0) return;
        var now = DateTime.UtcNow;
        var watches = await database.GetCollection<ChannelWatch>(ChannelWatch.Collection)
            .Find(w => w.ChannelId == update.PeerId && w.Expires > now).ToListAsync();
        if (watches.Count == 0) return;
        var channel = await channels.GetAsync((long?)update.PeerId);
        if (channel == null || channel.IsDeleted) return;
        var viewers = watches.Select(w => w.UserId).Distinct().ToList();
        var members = await database.GetCollection<MongoDB.Bson.BsonDocument>("eventflow-channelmemberreadmodel")
            .Find(new MongoDB.Bson.BsonDocument { { "ChannelId", update.PeerId },
                { "UserId", new MongoDB.Bson.BsonDocument("$in", new MongoDB.Bson.BsonArray(viewers)) } }).ToListAsync();
        var blocked = members.Where(m => m.GetValue("Kicked", false).ToBoolean() || !m.GetValue("Left", false).ToBoolean())
            .Select(m => m["UserId"].ToInt64()).ToHashSet();
        if (string.IsNullOrEmpty(channel.UserName))
        {
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var peeks = await database.GetCollection<ChatInvitePeekDocument>("chat_invite_peeks")
                .Find(p => p.PeerId == update.PeerId && viewers.Contains(p.UserId) && p.Expires > timestamp).ToListAsync();
            blocked.UnionWith(viewers.Except(peeks.Select(p => p.UserId)));
        }
        foreach (var watch in watches)
        {
            if (blocked.Contains(watch.UserId) || update.ExcludeUserId == watch.UserId ||
                update.ExcludeAuthKeyId == watch.Key || update.ExcludeUserIds?.Contains(watch.UserId) == true) continue;
            await sender.PushMessageToPeerAsync(new Peer(PeerType.User, watch.UserId), new TUpdateShort
            {
                Update = new TUpdateChannelTooLong { ChannelId = watch.ChannelId },
                Date = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            }, onlySendToThisAuthKeyId: watch.Key);
        }
    }
}
