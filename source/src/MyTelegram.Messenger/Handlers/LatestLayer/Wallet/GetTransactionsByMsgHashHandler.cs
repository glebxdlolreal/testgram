using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.getTransactionsByMsgHash</summary>
internal sealed class GetTransactionsByMsgHashHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestGetTransactionsByMsgHash, Schema.Wallet.ITransactions>
{
    protected override Task<Schema.Wallet.ITransactions> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestGetTransactionsByMsgHash obj) =>
        wallets.GetTransactionsByMsgHash(input, obj);
}
