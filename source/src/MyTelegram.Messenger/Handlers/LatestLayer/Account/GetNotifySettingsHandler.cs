using MyTelegram.Messenger.Services.Notifications;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Gets current notification settings for a given user/group, from all users/all groups, or for a forum topic.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.getNotifySettings"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetNotifySettingsHandler(
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    ILayeredService<IPeerNotifySettingsConverter> layeredService,
    IPeerTopicNotifySettingsStore? topicNotifySettingsStore = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestGetNotifySettings,
        MyTelegram.Schema.IPeerNotifySettings>
{
    protected override async Task<MyTelegram.Schema.IPeerNotifySettings> HandleCoreAsync(IRequestInput input,
        MyTelegram.Schema.Account.RequestGetNotifySettings obj)
    {
        var userId = input.UserId;

        if (obj.Peer is TInputNotifyForumTopic forumTopic)
        {
            var topicPeer = peerHelper.GetPeer(forumTopic.Peer, userId);
            if (topicNotifySettingsStore != null)
            {
                var topicSettings = await topicNotifySettingsStore.GetAsync(
                    userId,
                    topicPeer.PeerType,
                    topicPeer.PeerId,
                    forumTopic.TopMsgId);
                if (topicSettings != null)
                {
                    return layeredService.GetConverter(input.Layer).ToPeerNotifySettings(topicSettings);
                }
            }

            // Fall back to peer settings if the topic has no override.
            var fallbackId = PeerNotifySettingsId.Create(userId, topicPeer.PeerType, topicPeer.PeerId);
            var fallback = await queryProcessor.ProcessAsync(new GetPeerNotifySettingsByIdQuery(fallbackId.Value), CancellationToken.None);
            return layeredService.GetConverter(input.Layer).ToPeerNotifySettings(fallback);
        }

        var (peerType, peerId) = obj.Peer switch
        {
            TInputNotifyPeer inputNotifyPeer => AsTarget(peerHelper.GetPeer(inputNotifyPeer.Peer, userId)),
            TInputNotifyUsers => (PeerType.User, 0L),
            TInputNotifyChats => (PeerType.Chat, 0L),
            TInputNotifyBroadcasts => (PeerType.Channel, 0L),
            _ => throw new ArgumentOutOfRangeException(nameof(obj))
        };

        var id = PeerNotifySettingsId.Create(userId, peerType, peerId);
        var peerNotifySettingsReadModel = await queryProcessor.ProcessAsync(
            new GetPeerNotifySettingsByIdQuery(id.Value), CancellationToken.None);

        return layeredService.GetConverter(input.Layer).ToPeerNotifySettings(peerNotifySettingsReadModel);
    }

    private static (PeerType, long) AsTarget(Peer peer) => (peer.PeerType, peer.PeerId);
}
