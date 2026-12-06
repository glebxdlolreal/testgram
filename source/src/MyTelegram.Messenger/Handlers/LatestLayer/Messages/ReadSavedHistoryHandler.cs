using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Mark messages as read in a <a href="https://corefork.telegram.org/api/monoforum">monoforum topic »</a>.
/// Possible errors
/// Code Type Description
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 PARENT_PEER_INVALID The specified <code>parent_peer</code> is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.readSavedHistory"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ReadSavedHistoryHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IChannelAppService channelAppService,
    IQueryProcessor queryProcessor,
    IMongoDatabase mongoDatabase,
    IObjectMessageSender objectMessageSender) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestReadSavedHistory, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestReadSavedHistory obj)
    {
        if (obj.ParentPeer is TInputPeerEmpty)
        {
            RpcErrors.RpcErrors400.ParentPeerInvalid.ThrowRpcError();
        }

        await accessHashHelper.CheckAccessHashAsync(input, obj.ParentPeer);
        var parentPeer = peerHelper.GetPeer(obj.ParentPeer, input.UserId);
        if (parentPeer == null || parentPeer.PeerType != PeerType.Channel)
        {
            RpcErrors.RpcErrors400.ParentPeerInvalid.ThrowRpcError();
        }

        var monoforum = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(parentPeer!.PeerId));
        if (monoforum == null || !monoforum.IsMonoforum)
        {
            RpcErrors.RpcErrors400.ParentPeerInvalid.ThrowRpcError();
        }

        if (obj.Peer is TInputPeerEmpty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerType is not (PeerType.User or PeerType.Self))
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        await MonoforumAccessHelper.EnsureCanReadTopicAsync(monoforum!, peer!, input.UserId, channelAppService);

        if (obj.MaxId <= 0)
        {
            return new TBoolTrue();
        }

        var normalizedPeer = SavedMessagesHelper.NormalizeSavedPeer(peer!, input.UserId);
        var messageReadModel = await queryProcessor.ProcessAsync(new GetMessageByIdQuery(MessageId.Create(parentPeer.PeerId, obj.MaxId).Value));
        if (messageReadModel == null)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var stateMap = await MonoForumTopicStateHelper.GetStatesAsync(mongoDatabase, parentPeer.PeerId, input.UserId, [normalizedPeer]);
        var state = stateMap.GetValueOrDefault(MonoForumTopicStateHelper.BuildId(parentPeer.PeerId, input.UserId, normalizedPeer));
        if (MonoForumTopicStateHelper.GetReadInboxMaxId(state) >= obj.MaxId)
        {
            return new TBoolTrue();
        }

        await MonoForumTopicStateHelper.UpsertReadInboxMaxIdAsync(mongoDatabase, parentPeer.PeerId, input.UserId, normalizedPeer, obj.MaxId);

        var updates = new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateReadMonoForumInbox
            {
                ChannelId = parentPeer.PeerId,
                SavedPeerId = GetSavedDialogsHandler.ToSchemaPeer(normalizedPeer),
                ReadMaxId = obj.MaxId
            }),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = DateTime.UtcNow.ToTimestamp()
        };
        await objectMessageSender.PushMessageToPeerAsync(input.UserId.ToUserPeer(), updates, input.PermAuthKeyId);
        return new TBoolTrue();
    }
}
