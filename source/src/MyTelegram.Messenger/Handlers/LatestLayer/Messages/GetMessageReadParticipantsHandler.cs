namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Get which users read a specific message: only available for groups and supergroups with at most
/// <a href="https://corefork.telegram.org/api/config#chat-read-mark-size-threshold"><code>chat_read_mark_size_threshold</code> members</a>;
/// read receipts are stored for
/// <a href="https://corefork.telegram.org/api/config#chat-read-mark-expire-period"><code>chat_read_mark_expire_period</code> seconds after the message was sent</a>.
/// Possible errors
/// Code Type Description
/// 400 CHAT_TOO_BIG This method is not available for groups with more than <code>chat_read_mark_size_threshold</code> members.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 MSG_TOO_OLD <code>chat_read_mark_expire_period</code> seconds have passed since the message was sent, read receipts were deleted.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getMessageReadParticipants"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetMessageReadParticipantsHandler(
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    IChannelAppService channelAppService,
    IAccessHashHelper2 accessHashHelper2,
    IAppConfigHelper? appConfigHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetMessageReadParticipants, TVector<MyTelegram.Schema.IReadParticipantDate>>
{
    /// <summary>Matches <c>appConfig.chat_read_mark_size_threshold</c> in <c>AppConfigHelper.g.cs</c>.</summary>
    internal const int ChatReadMarkSizeThreshold = 100;

    protected override async Task<TVector<MyTelegram.Schema.IReadParticipantDate>> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestGetMessageReadParticipants obj)
    {
        if (obj.Peer is null or TInputPeerEmpty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        await accessHashHelper2.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerId <= 0 || peer.PeerType is not (PeerType.Channel or PeerType.Chat))
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var ownerPeerId = peer!.PeerType == PeerType.Channel ? peer.PeerId : input.UserId;

        if (peer.PeerType == PeerType.Channel)
        {
            var channelReadModel = await channelAppService.GetAsync((long?)peer.PeerId);
            if (channelReadModel == null || channelReadModel.IsDeleted || channelReadModel.Broadcast)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }

            // Read receipts are visible only to members.
            if (await channelAppService.SendRpcErrorIfNotChannelMemberAsync(input, channelReadModel!))
            {
                return null!;
            }

            var sizeThreshold = appConfigHelper?.GetInt32Value("chat_read_mark_size_threshold", ChatReadMarkSizeThreshold)
                                ?? ChatReadMarkSizeThreshold;
            if ((channelReadModel!.ParticipantsCount ?? 0) > sizeThreshold)
            {
                RpcErrors.RpcErrors400.ChatTooBig.ThrowRpcError();
            }
        }

        if (obj.MsgId <= 0)
        {
            RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
        }

        var messageReadModel = await queryProcessor.ProcessAsync(
            new GetMessageByPeerIdAndMessageIdQuery(ownerPeerId, obj.MsgId));
        if (messageReadModel == null ||
            (peer.PeerType != PeerType.Channel && messageReadModel.ToPeerId != peer.PeerId))
        {
            RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
        }

        var expirePeriod = appConfigHelper?.GetInt32Value("chat_read_mark_expire_period", MyTelegramConsts.ChatReadMarkExpirePeriod)
                           ?? MyTelegramConsts.ChatReadMarkExpirePeriod;
        if (CurrentDate - messageReadModel!.Date > expirePeriod)
        {
            RpcErrors.RpcErrors400.MsgTooOld.ThrowRpcError();
        }

        var readModels = await queryProcessor.ProcessAsync(
            new GetMessageReadParticipantsQuery(input.UserId, peer.PeerId, obj.MsgId),
            default);
        return [.. readModels.Select(p => new TReadParticipantDate { Date = p.Date, UserId = p.ReaderPeerId })];
    }
}
