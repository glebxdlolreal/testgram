using MyTelegram.Messenger.Services.Wallets;
using Toncenter = MyTelegram.Schema.Toncenter;
using Wallet = MyTelegram.Schema.Wallet;

namespace MyTelegram.Messenger.Handlers;

internal sealed class InvokeWithWalletNetworkHandler(IHandlerHelper handlers, IAppConfigHelper config)
    : BaseObjectHandler<RequestInvokeWithWalletNetwork, IObject>
{
    protected override Task<IObject> HandleCoreAsync(IRequestInput input, RequestInvokeWithWalletNetwork request)
    {
        var ns = request.Query.GetType().Namespace;
        if (request.Network is not (-239 or -3) || request.Query is IHasSubQuery ||
            (ns != typeof(Wallet.RequestGetState).Namespace && ns != typeof(Toncenter.RequestGetStreamingUrl).Namespace))
            RpcErrors.RpcErrors400.InputConstructorInvalid.ThrowRpcError();
        if (request.Network == -3)
            return SubQueryExecutor.ExecuteInnerAsync(handlers, input, request.Query);
        if (!config.GetBoolValue(WalletNetwork.Feature, false))
            new RpcError(400, "WALLET_MAINNET_UNAVAILABLE").ThrowRpcError();
        return WalletNetwork.RunMainnet(() => SubQueryExecutor.ExecuteInnerAsync(handlers, input, request.Query));
    }
}
