using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.tonConnectCreateSession</summary>
internal sealed class TonConnectCreateSessionHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestTonConnectCreateSession, Schema.ITonConnectSession>
{
    protected override Task<Schema.ITonConnectSession> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestTonConnectCreateSession obj) =>
        wallets.TonConnectCreateSession(input, obj);
}
