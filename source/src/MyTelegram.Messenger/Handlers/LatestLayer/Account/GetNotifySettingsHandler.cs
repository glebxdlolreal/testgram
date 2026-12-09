using Microsoft.Extensions.DependencyInjection;
using MyTelegram.Messenger.Services.Notifications;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Gets current notification settings for a given user/group, from all users/all groups, or for a forum topic.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.getNotifySettings"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetNotifySettingsHandler
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestGetNotifySettings,
        MyTelegram.Schema.IPeerNotifySettings>
{
    private readonly IQueryProcessor _queryProcessor;
    private readonly IPeerHelper _peerHelper;
    private readonly ILayeredService<IPeerNotifySettingsConverter> _layeredService;
    private readonly IChannelAppService? _channelAppService;
    private readonly IUserAppService? _userAppService;
    private readonly IPeerTopicNotifySettingsStore? _topicNotifySettingsStore;

    [ActivatorUtilitiesConstructor]
    public GetNotifySettingsHandler(
        IQueryProcessor queryProcessor,
        IPeerHelper peerHelper,
        ILayeredService<IPeerNotifySettingsConverter> layeredService,
        IChannelAppService? channelAppService,
        IUserAppService? userAppService,
        IPeerTopicNotifySettingsStore? topicNotifySettingsStore = null)
    {
        _queryProcessor = queryProcessor;
        _peerHelper = peerHelper;
        _layeredService = layeredService;
        _channelAppService = channelAppService;
        _userAppService = userAppService;
        _topicNotifySettingsStore = topicNotifySettingsStore;
    }

    public GetNotifySettingsHandler(
        IQueryProcessor queryProcessor,
        IPeerHelper peerHelper,
        ILayeredService<IPeerNotifySettingsConverter> layeredService,
        IPeerTopicNotifySettingsStore? topicNotifySettingsStore = null)
        : this(queryProcessor, peerHelper, layeredService, null, null, topicNotifySettingsStore)
    {
    }

    protected override async Task<MyTelegram.Schema.IPeerNotifySettings> HandleCoreAsync(IRequestInput input,
        MyTelegram.Schema.Account.RequestGetNotifySettings obj)
    {
        var userId = input.UserId;

        if (obj.Peer is TInputNotifyForumTopic forumTopic)
        {
            if (forumTopic.TopMsgId <= 0)
            {
                RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
            }

            var topicPeer = _peerHelper.GetPeer(forumTopic.Peer, userId);
            if (await ValidatePeerAsync(input, topicPeer))
            {
                return null!;
            }

            if (_topicNotifySettingsStore != null)
            {
                var topicSettings = await _topicNotifySettingsStore.GetAsync(
                    userId,
                    topicPeer!.PeerType,
                    topicPeer.PeerId,
                    forumTopic.TopMsgId);
                if (topicSettings != null)
                {
                    return _layeredService.GetConverter(input.Layer).ToPeerNotifySettings(topicSettings);
                }
            }

            // Fall back to peer settings if the topic has no override.
            var fallbackId = PeerNotifySettingsId.Create(userId, topicPeer!.PeerType, topicPeer.PeerId);
            var fallback = await _queryProcessor.ProcessAsync(new GetPeerNotifySettingsByIdQuery(fallbackId.Value), CancellationToken.None);
            return _layeredService.GetConverter(input.Layer).ToPeerNotifySettings(fallback);
        }

        PeerType peerType;
        long peerId;
        switch (obj.Peer)
        {
            case TInputNotifyPeer inputNotifyPeer:
                var peer = _peerHelper.GetPeer(inputNotifyPeer.Peer, userId);
                if (await ValidatePeerAsync(input, peer))
                {
                    return null!;
                }

                peerType = peer!.PeerType;
                peerId = peer.PeerId;
                break;
            case TInputNotifyUsers:
                peerType = PeerType.User;
                peerId = 0L;
                break;
            case TInputNotifyChats:
                peerType = PeerType.Chat;
                peerId = 0L;
                break;
            case TInputNotifyBroadcasts:
                peerType = PeerType.Channel;
                peerId = 0L;
                break;
            default:
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                return null!;
        }

        var id = PeerNotifySettingsId.Create(userId, peerType, peerId);
        var peerNotifySettingsReadModel = await _queryProcessor.ProcessAsync(
            new GetPeerNotifySettingsByIdQuery(id.Value), CancellationToken.None);

        return _layeredService.GetConverter(input.Layer).ToPeerNotifySettings(peerNotifySettingsReadModel);
    }

    private async Task<bool> ValidatePeerAsync(IRequestInput input, Peer? peer)
    {
        if (peer == null || peer.PeerType == PeerType.Empty || peer.PeerId == 0)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        switch (peer!.PeerType)
        {
            case PeerType.Channel:
                if (_channelAppService != null)
                {
                    var channelReadModel = await _channelAppService.GetAsync((long?)peer.PeerId);
                    if (channelReadModel == null)
                    {
                        RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
                    }

                    if (await _channelAppService.SendRpcErrorIfNotChannelMemberAsync(input, channelReadModel!))
                    {
                        return true;
                    }
                }
                break;

            case PeerType.User:
                if (_userAppService != null)
                {
                    var userReadModel = await _userAppService.GetAsync((long?)peer.PeerId);
                    if (userReadModel == null)
                    {
                        RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                    }
                }
                break;
        }

        return false;
    }
}
