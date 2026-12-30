using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.getGaslessInfo</summary>
internal sealed class GetGaslessInfoHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestGetGaslessInfo, Schema.IUpdates>
{
    protected override Task<Schema.IUpdates> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestGetGaslessInfo obj) =>
        wallets.GetGaslessInfo(input, obj);
}
