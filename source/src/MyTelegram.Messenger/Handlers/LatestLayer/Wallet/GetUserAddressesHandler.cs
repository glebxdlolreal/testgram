using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.getUserAddresses</summary>
internal sealed class GetUserAddressesHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestGetUserAddresses, Schema.Wallet.IUserAddresses>
{
    protected override Task<Schema.Wallet.IUserAddresses> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestGetUserAddresses obj) =>
        wallets.GetUserAddresses(input, obj);
}
