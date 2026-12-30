using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Toncenter;

/// <summary>See https://corefork.telegram.org/method/toncenter.performApiRequest</summary>
internal sealed class PerformApiRequestHandler(WalletService wallets, IHandlerHelper handlers,
    IAppConfigHelper config, IEnumerable<IFromMessageContextValidator> contextValidators)
    : RpcResultObjectHandler<Schema.Toncenter.RequestPerformApiRequest, Schema.Toncenter.IApiResponse>,
        IDistinctObjectHandler
{
    protected override async Task<Schema.Toncenter.IApiResponse> HandleCoreAsync(
        IRequestInput input, Schema.Toncenter.RequestPerformApiRequest obj)
    {
        if (WalletNetwork.IsMainnet || obj.Endpoint != WalletNetwork.TransportEndpoint)
            return await wallets.PerformApiRequest(input, obj);

        if (!config.GetBoolValue(WalletNetwork.Feature, false))
            new RpcError(400, "WALLET_MAINNET_UNAVAILABLE").ThrowRpcError();
        if (!obj.Post || obj.Query != null)
            RpcErrors.RpcErrors400.InputConstructorInvalid.ThrowRpcError();

        var query = WalletNetwork.DecodeQuery(obj.Payload);
        if (query is Schema.Toncenter.RequestPerformApiRequest { Endpoint: WalletNetwork.TransportEndpoint })
            RpcErrors.RpcErrors400.InputConstructorInvalid.ThrowRpcError();

        foreach (var validator in contextValidators)
            await validator.ValidateAsync(input, query);

        // Keep the transport's authenticated input. The selected handler still enforces
        // its session, feature, ownership, and wallet-specific password checks.
        var response = await WalletNetwork.RunMainnet(() => SubQueryExecutor.ExecuteInnerAsync(handlers, input, query));
        var result = response is TRpcResult rpc ? rpc.Result : response;
        return new Schema.Toncenter.TApiResponse
        {
            Response = new TDataJSON { Data = Convert.ToBase64String(result.ToBytes()) }
        };
    }
}
