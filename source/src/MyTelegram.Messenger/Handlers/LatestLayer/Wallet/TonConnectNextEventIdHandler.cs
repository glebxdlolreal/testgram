using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.tonConnectNextEventId</summary>
internal sealed class TonConnectNextEventIdHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestTonConnectNextEventId, Schema.ITonConnectNextEventId>
{
    protected override Task<Schema.ITonConnectNextEventId> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestTonConnectNextEventId obj) =>
        wallets.TonConnectNextEventId(input, obj);
}
