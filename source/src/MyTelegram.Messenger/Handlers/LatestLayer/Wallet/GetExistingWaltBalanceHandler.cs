using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.getExistingWaltBalance</summary>
internal sealed class GetExistingWaltBalanceHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestGetExistingWaltBalance, Schema.Wallet.IExistingBalance>
{
    protected override Task<Schema.Wallet.IExistingBalance> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestGetExistingWaltBalance obj) =>
        wallets.GetExistingWaltBalance(input, obj);
}
