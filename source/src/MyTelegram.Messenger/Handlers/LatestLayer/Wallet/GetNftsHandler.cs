using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.getNfts</summary>
internal sealed class GetNftsHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestGetNfts, Schema.Wallet.INftItems>
{
    protected override Task<Schema.Wallet.INftItems> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestGetNfts obj) =>
        wallets.GetNfts(input, obj);
}
