using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.getState</summary>
internal sealed class GetStateHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestGetState, Schema.IWalletState>
{
    protected override Task<Schema.IWalletState> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestGetState obj) =>
        wallets.GetState(input, obj);
}
