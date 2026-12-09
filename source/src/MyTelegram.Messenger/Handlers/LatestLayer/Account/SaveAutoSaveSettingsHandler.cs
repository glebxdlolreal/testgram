using MyTelegram.Messenger.Services.AccountSettings;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Modify autosave settings
/// Possible errors
/// Code Type Description
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.saveAutoSaveSettings"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SaveAutoSaveSettingsHandler(
    IUserMediaSettingsStore mediaSettingsStore,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IObjectMessageSender? objectMessageSender = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestSaveAutoSaveSettings, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestSaveAutoSaveSettings obj)
    {
        if (obj.Settings == null)
        {
            RpcErrors.RpcErrors400.SettingsInvalid.ThrowRpcError();
        }

        Peer? targetPeer = null;
        if (obj.Peer != null)
        {
            if (obj.Peer is TInputPeerEmpty)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }

            await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
            targetPeer = peerHelper.GetPeer(obj.Peer, input.UserId);
            if (targetPeer.PeerId == 0)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }
        }
        else if (!obj.Users && !obj.Chats && !obj.Broadcasts)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        await mediaSettingsStore.SaveAutoSaveSettingsAsync(
            input.UserId,
            obj.Users,
            obj.Chats,
            obj.Broadcasts,
            targetPeer,
            obj.Settings!);

        if (objectMessageSender != null)
        {
            var updates = new TUpdates
            {
                Updates = [new TUpdateAutoSaveSettings()],
                Users = [],
                Chats = [],
                Date = CurrentDate,
                Seq = 0
            };
            await objectMessageSender.PushMessageToPeerAsync(
                input.UserId.ToUserPeer(),
                updates,
                excludeAuthKeyId: input.PermAuthKeyId);
        }

        return new TBoolTrue();
    }
}
