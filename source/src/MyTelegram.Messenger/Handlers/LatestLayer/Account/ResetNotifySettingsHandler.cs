using MongoDB.Driver;
using MyTelegram.Messenger.Services.Notifications;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Resets all notification settings from users and groups.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.resetNotifySettings"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ResetNotifySettingsHandler(
    IMongoDatabase database,
    ICommandBus commandBus,
    IPeerTopicNotifySettingsStore topicNotifySettingsStore,
    ILayeredService<IPeerNotifySettingsConverter> notifySettingsConverter,
    IObjectMessageSender objectMessageSender)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestResetNotifySettings, IBool>
{
    private const string NotifySettingsCollectionName = "eventflow-peernotifysettingsreadmodel";

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestResetNotifySettings obj)
    {
        var userId = input.UserId;
        var collection = database.GetCollection<PeerNotifySettingsReadModel>(NotifySettingsCollectionName);
        var existingRows = await collection
            .Find(Builders<PeerNotifySettingsReadModel>.Filter.Eq(p => p.OwnerPeerId, userId))
            .ToListAsync();

        var defaultTl = notifySettingsConverter
            .GetConverter(Layers.LayerLatest)
            .ToPeerNotifySettings(PeerNotifySettings.DefaultSettings);

        var pushedUpdates = new List<IUpdate>();
        var resetCategories = new HashSet<PeerType>();

        foreach (var row in existingRows)
        {
            var aggregateId = PeerNotifySettingsId.Create(userId, row.PeerType, row.PeerId);
            await commandBus.PublishAsync(new ResetPeerNotifySettingsCommand(aggregateId, userId, row.PeerType, row.PeerId));

            if (row.PeerId == 0)
            {
                resetCategories.Add(row.PeerType);
            }

            var notifyPeer = ToNotifyPeer(row.PeerType, row.PeerId);
            if (notifyPeer != null)
            {
                pushedUpdates.Add(new TUpdateNotifySettings
                {
                    Peer = notifyPeer,
                    NotifySettings = defaultTl
                });
            }
        }

        // Ensure all three default categories are broadcast as reset even if not previously customized.
        foreach (var category in new[] { PeerType.User, PeerType.Chat, PeerType.Channel })
        {
            if (resetCategories.Add(category))
            {
                var notifyPeer = ToNotifyPeer(category, 0);
                if (notifyPeer != null)
                {
                    pushedUpdates.Add(new TUpdateNotifySettings
                    {
                        Peer = notifyPeer,
                        NotifySettings = defaultTl
                    });
                }
            }
        }

        // Clear all per-topic overrides and push reset updates for them as well.
        var removedTopics = await topicNotifySettingsStore.DeleteAllForUserAsync(userId);
        foreach (var topic in removedTopics)
        {
            var tlPeer = new Peer(topic.PeerType, topic.PeerId).ToPeer();
            if (tlPeer != null)
            {
                pushedUpdates.Add(new TUpdateNotifySettings
                {
                    Peer = new TNotifyForumTopic { Peer = tlPeer, TopMsgId = topic.TopMsgId },
                    NotifySettings = defaultTl
                });
            }
        }

        if (pushedUpdates.Count > 0)
        {
            var updates = new TUpdates
            {
                Updates = new TVector<IUpdate>(pushedUpdates),
                Users = [],
                Chats = [],
                Date = CurrentDate,
                Seq = 0
            };

            await objectMessageSender.PushMessageToPeerAsync(
                userId.ToUserPeer(),
                updates,
                excludeAuthKeyId: input.PermAuthKeyId);
        }

        return new TBoolTrue();
    }

    private static INotifyPeer? ToNotifyPeer(PeerType peerType, long peerId)
    {
        if (peerId != 0)
        {
            var tlPeer = new Peer(peerType, peerId).ToPeer();
            return tlPeer == null ? null : new TNotifyPeer { Peer = tlPeer };
        }

        return peerType switch
        {
            PeerType.Chat => new TNotifyChats(),
            PeerType.Channel => new TNotifyBroadcasts(),
            _ => new TNotifyUsers()
        };
    }
}
