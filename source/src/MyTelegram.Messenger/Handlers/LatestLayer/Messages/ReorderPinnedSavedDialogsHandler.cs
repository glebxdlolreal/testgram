using MyTelegram.Messenger.Services.Premium;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Reorder pinned <a href="https://corefork.telegram.org/api/saved-messages">saved message dialogs »</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.reorderPinnedSavedDialogs"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ReorderPinnedSavedDialogsHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    ISavedDialogAppService savedDialogAppService,
    IPremiumLimitResolver premiumLimitResolver,
    IObjectMessageSender objectMessageSender) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestReorderPinnedSavedDialogs, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestReorderPinnedSavedDialogs obj)
    {
        var peers = new List<Peer>(obj.Order.Count);
        foreach (var item in obj.Order)
        {
            if (item is not TInputDialogPeer inputDialogPeer || inputDialogPeer.Peer is TInputPeerEmpty)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }

            var rawPeer = ((TInputDialogPeer)item).Peer;
            await accessHashHelper.CheckAccessHashAsync(input, rawPeer);

            var peer = peerHelper.GetPeer(rawPeer, input.UserId);
            if (peer == null || peer.PeerType == PeerType.Empty)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }

            peers.Add(SavedMessagesHelper.NormalizeSavedPeer(peer!, input.UserId));
        }

        var maxPinned = await premiumLimitResolver.GetLimitAsync(input.UserId, PremiumLimit.SavedDialogsPinned);
        var updatedOrder = await savedDialogAppService.ReorderPinnedPeersAsync(input.UserId, peers, obj.Force, maxPinned);

        var update = new TUpdateShort
        {
            Update = new TUpdatePinnedSavedDialogs
            {
                Order = new TVector<IDialogPeer>(updatedOrder.Select(p => (IDialogPeer)new TDialogPeer
                {
                    Peer = GetSavedDialogsHandler.ToSchemaPeer(p)
                }))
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
