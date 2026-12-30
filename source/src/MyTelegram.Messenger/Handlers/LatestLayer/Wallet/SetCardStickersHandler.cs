
using MyTelegram.Messenger.Services.Wallets;
using MyTelegram.Schema.Wallet;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.setCardStickers</summary>
internal sealed class SetCardStickersHandler(WalletService wallets) : RpcResultObjectHandler<RequestSetCardStickers, ICard>
{
    protected override Task<ICard> HandleCoreAsync(IRequestInput input, RequestSetCardStickers obj) =>
        wallets.SetCardAsync(input.UserId, obj);
}

