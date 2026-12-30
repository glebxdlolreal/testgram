using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.tonConnectClaimRequest</summary>
internal sealed class TonConnectClaimRequestHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestTonConnectClaimRequest, IBool>
{
    protected override Task<IBool> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestTonConnectClaimRequest obj) =>
        wallets.TonConnectClaimRequest(input, obj);
}
