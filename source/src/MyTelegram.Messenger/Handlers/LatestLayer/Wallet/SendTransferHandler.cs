using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.sendTransfer</summary>
internal sealed class SendTransferHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestSendTransfer, Schema.IUpdates>
{
    protected override Task<Schema.IUpdates> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestSendTransfer obj) =>
        wallets.SendTransfer(input, obj);
}
