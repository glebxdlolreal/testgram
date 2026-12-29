using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://core.telegram.org/method/wallet.fetchEncryptedSecretPhrasePart</summary>
internal sealed class FetchEncryptedSecretPhrasePartHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestFetchEncryptedSecretPhrasePart, Schema.Wallet.IEncryptedSecretPhrasePart>
{
    protected override Task<Schema.Wallet.IEncryptedSecretPhrasePart> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestFetchEncryptedSecretPhrasePart obj) =>
        wallets.FetchEncryptedSecretPhrasePart(input, obj);
}
