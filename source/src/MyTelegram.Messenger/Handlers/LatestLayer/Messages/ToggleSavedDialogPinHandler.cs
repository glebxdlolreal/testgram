using MyTelegram.Messenger.Services.Premium;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Pin or unpin a <a href="https://corefork.telegram.org/api/saved-messages">saved message dialog »</a>.
/// Possible errors
/// Code Type Description
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 PINNED_DIALOGS_TOO_MUCH Too many pinned dialogs.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.toggleSavedDialogPin"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ToggleSavedDialogPinHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    ISavedDialogAppService savedDialogAppService,
    IPremiumLimitResolver premiumLimitResolver,
    IObjectMessageSender objectMessageSender) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestToggleSavedDialogPin, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestToggleSavedDialogPin obj)
    {
        if (obj.Peer is not TInputDialogPeer inputDialogPeer || inputDialogPeer.Peer is TInputPeerEmpty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var rawInputPeer = ((TInputDialogPeer)obj.Peer).Peer;
        await accessHashHelper.CheckAccessHashAsync(input, rawInputPeer);

        var peer = peerHelper.GetPeer(rawInputPeer, input.UserId);
        if (peer == null || peer.PeerType == PeerType.Empty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var normalized = SavedMessagesHelper.NormalizeSavedPeer(peer!, input.UserId);
        var maxPinned = await premiumLimitResolver.GetLimitAsync(input.UserId, PremiumLimit.SavedDialogsPinned);
        await savedDialogAppService.SetPinnedPeerAsync(input.UserId, normalized, obj.Pinned, maxPinned);

        var update = new TUpdateShort
        {
            Update = new TUpdateSavedDialogPinned
            {
                Pinned = obj.Pinned,
                Peer = new TDialogPeer
                {
                    Peer = GetSavedDialogsHandler.ToSchemaPeer(normalized)
                }
            },
            Date = DateTime.UtcNow.ToTimestamp()
        };

        await objectMessageSender.PushMessageToPeerAsync(
            input.UserId.ToUserPeer(),
            update,
            excludeAuthKeyId: input.PermAuthKeyId);

        return new TBoolTrue();
    }
}
