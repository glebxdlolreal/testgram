using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers;

internal sealed class InvokeWithWalletNetworkHandler(IHandlerHelper handlers, IAppConfigHelper config)
    : BaseObjectHandler<RequestInvokeWithWalletNetwork, IObject>
{
    protected override Task<IObject> HandleCoreAsync(IRequestInput input, RequestInvokeWithWalletNetwork request)
    {
        if (request.Network is not (-239 or -3) || !WalletNetwork.AllowsRequest(request.Query.GetType()))
            RpcErrors.RpcErrors400.InputConstructorInvalid.ThrowRpcError();
        if (request.Network == -3)
            return SubQueryExecutor.ExecuteInnerAsync(handlers, input, request.Query);
        if (!config.GetBoolValue(WalletNetwork.Feature, false))
            new RpcError(400, "WALLET_MAINNET_UNAVAILABLE").ThrowRpcError();
        return WalletNetwork.RunMainnet(() => SubQueryExecutor.ExecuteInnerAsync(handlers, input, request.Query));
    }
}
