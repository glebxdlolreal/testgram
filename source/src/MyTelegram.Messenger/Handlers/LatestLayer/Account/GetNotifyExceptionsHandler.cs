using MongoDB.Driver;
using MyTelegram.Messenger.Services.Notifications;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Returns list of chats with non-default notification settings
/// <para><c>See <a href="https://corefork.telegram.org/method/account.getNotifyExceptions"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetNotifyExceptionsHandler(
    IMongoDatabase database,
    IPeerHelper peerHelper,
    IPeerTopicNotifySettingsStore topicNotifySettingsStore,
    ILayeredService<IPeerNotifySettingsConverter> notifySettingsConverter,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IPhotoAppService photoAppService,
    IUserConverterService userConverterService,
    IChatConverterService chatConverterService)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestGetNotifyExceptions, MyTelegram.Schema.IUpdates>
{
    private const string NotifySettingsCollectionName = "eventflow-peernotifysettingsreadmodel";

    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestGetNotifyExceptions obj)
    {
        var userId = input.UserId;
        var now = CurrentDate;
        var converter = notifySettingsConverter.GetConverter(input.Layer);

        PeerType? filterPeerType = null;
        long? filterPeerId = null;
        if (obj.Peer != null)
        {
            switch (obj.Peer)
            {
                case TInputNotifyUsers:
                    filterPeerType = PeerType.User;
                    break;
                case TInputNotifyChats:
                    filterPeerType = PeerType.Chat;
                    break;
                case TInputNotifyBroadcasts:
                    filterPeerType = PeerType.Channel;
                    break;
                case TInputNotifyPeer inputNotifyPeer:
                    var target = peerHelper.GetPeer(inputNotifyPeer.Peer, userId);
                    filterPeerType = target.PeerType;
                    filterPeerId = target.PeerId;
                    break;
                case TInputNotifyForumTopic forumTopic:
                    var forumPeer = peerHelper.GetPeer(forumTopic.Peer, userId);
                    filterPeerType = forumPeer.PeerType;
                    filterPeerId = forumPeer.PeerId;
                    break;
            }
        }

        var collection = database.GetCollection<PeerNotifySettingsReadModel>(NotifySettingsCollectionName);
        var filters = new List<FilterDefinition<PeerNotifySettingsReadModel>>
        {
            Builders<PeerNotifySettingsReadModel>.Filter.Eq(p => p.OwnerPeerId, userId),
            Builders<PeerNotifySettingsReadModel>.Filter.Ne(p => p.PeerId, 0L)
        };
        if (filterPeerType.HasValue)
        {
            filters.Add(Builders<PeerNotifySettingsReadModel>.Filter.Eq(p => p.PeerType, filterPeerType.Value));
        }

        if (filterPeerId.HasValue)
        {
            filters.Add(Builders<PeerNotifySettingsReadModel>.Filter.Eq(p => p.PeerId, filterPeerId.Value));
        }

        var peerRows = await collection
            .Find(Builders<PeerNotifySettingsReadModel>.Filter.And(filters))
            .ToListAsync();

        var topicRows = await topicNotifySettingsStore.GetAllForUserAsync(userId, filterPeerType, filterPeerId);

        var updates = new List<IUpdate>();
        var userIds = new HashSet<long>();
        var channelIds = new HashSet<long>();

        foreach (var row in peerRows)
        {
            var settings = row.NotifySettings;
            if (settings == null || !IsException(settings, now, obj.CompareSound, obj.CompareStories))
            {
                continue;
            }

            var peer = new Peer(row.PeerType, row.PeerId);
            var tlPeer = peer.ToPeer();
            if (tlPeer == null)
            {
                continue;
            }

            updates.Add(new TUpdateNotifySettings
            {
                Peer = new TNotifyPeer { Peer = tlPeer },
                NotifySettings = converter.ToPeerNotifySettings(settings)
            });

            CollectPeerEntityId(peer, userIds, channelIds);
        }

        foreach (var topicRow in topicRows)
        {
            if (obj.Peer is TInputNotifyForumTopic requestedTopic && topicRow.TopMsgId != requestedTopic.TopMsgId)
            {
                continue;
            }

            if (!IsException(topicRow.Settings, now, obj.CompareSound, obj.CompareStories))
            {
                continue;
            }

            var peer = new Peer(topicRow.PeerType, topicRow.PeerId);
            var tlPeer = peer.ToPeer();
            if (tlPeer == null)
            {
                continue;
            }

            updates.Add(new TUpdateNotifySettings
            {
                Peer = new TNotifyForumTopic { Peer = tlPeer, TopMsgId = topicRow.TopMsgId },
                NotifySettings = converter.ToPeerNotifySettings(topicRow.Settings)
            });

            CollectPeerEntityId(peer, userIds, channelIds);
        }

        var users = new List<IUser>();
        if (userIds.Count > 0)
        {
            var userModels = await userAppService.GetListAsync(userIds.ToList());
            var photos = await photoAppService.GetPhotosAsync(userModels);
            var tlUsers = await userConverterService.ToUserListAsync(input, userModels, photos, layer: input.Layer);
            users.AddRange(tlUsers);
        }

        var chats = new List<IChat>();
        if (channelIds.Count > 0)
        {
            var channelModels = await channelAppService.GetListAsync(channelIds.ToList());
            var photos = await photoAppService.GetPhotosAsync(channelModels);
            var tlChats = chatConverterService.ToChannelList(input, channelModels, photos, null, layer: input.Layer);
            chats.AddRange(tlChats);
        }

        return new TUpdates
        {
            Updates = new TVector<IUpdate>(updates),
            Users = new TVector<IUser>(users),
            Chats = new TVector<IChat>(chats),
            Date = now,
            Seq = 0
        };
    }

    internal static bool IsException(PeerNotifySettings s, int now, bool compareSound, bool compareStories)
    {
        if (s.Silent == true || s.ShowPreviews == false || (s.MuteUntil.HasValue && s.MuteUntil.Value > now))
        {
            return true;
        }

        if (compareSound &&
            (s.IosSound != null || s.AndroidSound != null || s.OtherSound != null ||
             (!string.IsNullOrEmpty(s.Sound) && !string.Equals(s.Sound, "default", StringComparison.OrdinalIgnoreCase))))
        {
            return true;
        }

        if (compareStories &&
            (s.StoriesMuted != null || s.StoriesHideSender != null ||
             s.StoriesIosSound != null || s.StoriesAndroidSound != null || s.StoriesOtherSound != null))
        {
            return true;
        }

        return false;
    }

    private static void CollectPeerEntityId(Peer peer, HashSet<long> userIds, HashSet<long> channelIds)
    {
        switch (peer.PeerType)
        {
            case PeerType.User:
            case PeerType.Self:
                userIds.Add(peer.PeerId);
                break;
            case PeerType.Channel:
                channelIds.Add(peer.PeerId);
                break;
        }
    }
}
