using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Wallet;

/// <summary>See https://corefork.telegram.org/method/wallet.getProofChallenge</summary>
internal sealed class GetProofChallengeHandler(WalletService wallets)
    : RpcResultObjectHandler<Schema.Wallet.RequestGetProofChallenge, Schema.Wallet.IProofChallenge>
{
    protected override Task<Schema.Wallet.IProofChallenge> HandleCoreAsync(IRequestInput input, Schema.Wallet.RequestGetProofChallenge obj) =>
        wallets.GetProofChallenge(input, obj);
}
