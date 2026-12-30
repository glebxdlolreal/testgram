using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.tonConnectGetSessions</summary>
internal sealed class TonConnectGetSessionsHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestTonConnectGetSessions, Schema.Wallet.ITonConnectSessions>
{
    protected override Task<Schema.Wallet.ITonConnectSessions> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestTonConnectGetSessions obj) =>
        wallets.TonConnectGetSessions(input, obj);
}
