namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Get the exact read date of one of our messages, sent to a private chat with another user.
/// Can be only done for private outgoing messages not older than
/// <a href="https://corefork.telegram.org/api/config#pm-read-date-expire-period">appConfig.pm_read_date_expire_period »</a>.
/// If the <code>peer</code>'s <a href="https://corefork.telegram.org/constructor/userFull">userFull</a>.<code>read_dates_private</code>
/// flag is set, we will not be able to fetch the exact read date of messages we send to them, and a
/// <code>USER_PRIVACY_RESTRICTED</code> RPC error will be emitted.
/// Possible errors
/// Code Type Description
/// 400 MESSAGE_ID_INVALID The provided message id is invalid.
/// 400 MESSAGE_NOT_READ_YET The specified message wasn't read yet.
/// 400 MESSAGE_TOO_OLD The message is too old, the requested information is not available.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 403 USER_PRIVACY_RESTRICTED The user's privacy settings do not allow you to do this.
/// 403 YOUR_PRIVACY_RESTRICTED You cannot fetch the read date of this message because you have disallowed other users to do so for <em>your</em> messages; to fix, allow other users to see <em>your</em> exact last online date OR purchase a <a href="https://corefork.telegram.org/api/premium">Telegram Premium</a> subscription.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.getOutboxReadDate"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetOutboxReadDateHandler(
    IQueryProcessor queryProcessor,
    IUserAppService userAppService,
    IPeerHelper peerHelper,
    IPrivacyAppService privacyAppService,
    IAccessHashHelper2 accessHashHelper2,
    IAppConfigHelper? appConfigHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestGetOutboxReadDate, MyTelegram.Schema.IOutboxReadDate>
{
    protected override async Task<MyTelegram.Schema.IOutboxReadDate> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestGetOutboxReadDate obj)
    {
        if (obj.Peer is null or TInputPeerEmpty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        await accessHashHelper2.CheckAccessHashAsync(input, obj.Peer);
        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerType != PeerType.User || peer.PeerId <= 0 || peer.PeerId == input.UserId)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var targetUser = await userAppService.GetAsync((long?)peer!.PeerId);
        if (targetUser == null)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (obj.MsgId <= 0)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var messageReadModel = await queryProcessor.ProcessAsync(
            new GetMessageByIdQuery(MessageId.Create(input.UserId, obj.MsgId).Value));
        if (messageReadModel == null ||
            !messageReadModel.Out ||
            messageReadModel.SenderUserId != input.UserId ||
            messageReadModel.ToPeerType != PeerType.User ||
            messageReadModel.ToPeerId != peer.PeerId)
        {
            RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        }

        var expirePeriod = appConfigHelper?.GetInt32Value("pm_read_date_expire_period", MyTelegramConsts.ChatReadMarkExpirePeriod)
                           ?? MyTelegramConsts.ChatReadMarkExpirePeriod;
        if (CurrentDate - messageReadModel!.Date > expirePeriod)
        {
            RpcErrors.RpcErrors400.MessageTooOld.ThrowRpcError();
        }

        var date = await queryProcessor.ProcessAsync(new GetOutboxReadDateQuery(input.UserId, obj.MsgId, peer));
        if (date <= 0)
        {
            RpcErrors.RpcErrors400.MessageNotReadYet.ThrowRpcError();
        }

        // Recipient's privacy restricts exact read dates unconditionally (even for Premium callers).
        var toPeerPrivacy = await privacyAppService.GetGlobalPrivacySettingsAsync(peer.PeerId);
        if (toPeerPrivacy?.HideReadMarks ?? false)
        {
            RpcErrors.RpcErrors403.UserPrivacyRestricted.ThrowRpcError();
        }

        await privacyAppService.ApplyPrivacyAsync(
            input.UserId,
            peer.PeerId,
            _ => RpcErrors.RpcErrors403.UserPrivacyRestricted.ThrowRpcError(),
            PrivacyType.StatusTimestamp);

        // Non-Premium callers who hide their own read marks or last-seen status cannot view others' read dates.
        var selfUser = await userAppService.GetAsync(input.UserId);
        if (selfUser?.Premium != true)
        {
            var selfPrivacy = await privacyAppService.GetGlobalPrivacySettingsAsync(input.UserId);
            if (selfPrivacy?.HideReadMarks ?? false)
            {
                RpcErrors.RpcErrors403.YourPrivacyRestricted.ThrowRpcError();
            }

            await privacyAppService.ApplyPrivacyAsync(
                peer.PeerId,
                input.UserId,
                _ => RpcErrors.RpcErrors403.YourPrivacyRestricted.ThrowRpcError(),
                PrivacyType.StatusTimestamp);
        }

        return new TOutboxReadDate
        {
            Date = date
        };
    }
}
