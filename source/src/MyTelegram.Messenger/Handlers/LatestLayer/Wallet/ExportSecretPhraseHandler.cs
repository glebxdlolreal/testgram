using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.exportSecretPhrase</summary>
internal sealed class ExportSecretPhraseHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestExportSecretPhrase, Schema.Wallet.ISecretPhraseParts>
{
    protected override Task<Schema.Wallet.ISecretPhraseParts> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestExportSecretPhrase obj) =>
        wallets.ExportSecretPhrase(input, obj);
}
