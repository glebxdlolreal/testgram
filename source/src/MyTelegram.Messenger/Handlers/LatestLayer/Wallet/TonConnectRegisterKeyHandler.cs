using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.tonConnectRegisterKey</summary>
internal sealed class TonConnectRegisterKeyHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestTonConnectRegisterKey, Schema.Wallet.ITonConnectChallenge>
{
    protected override Task<Schema.Wallet.ITonConnectChallenge> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestTonConnectRegisterKey obj) =>
        wallets.TonConnectRegisterKey(input, obj);
}
