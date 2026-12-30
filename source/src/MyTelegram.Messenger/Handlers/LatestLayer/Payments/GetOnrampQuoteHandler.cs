
namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getOnrampQuote" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ] [Bot ] [Anonymous ]
/// </remarks>
internal sealed class GetOnrampQuoteHandler : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetOnrampQuote, MyTelegram.Schema.IOnrampQuote>
{
    protected override Task<MyTelegram.Schema.IOnrampQuote> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestGetOnrampQuote obj)
    {
        new RpcError(400, "ONRAMP_PROVIDER_INVALID").ThrowRpcError();
        throw new System.Diagnostics.UnreachableException();
    }
}

