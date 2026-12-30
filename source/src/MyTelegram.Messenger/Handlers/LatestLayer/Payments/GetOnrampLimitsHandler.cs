
namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getOnrampLimits" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ] [Bot ] [Anonymous ]
/// </remarks>
internal sealed class GetOnrampLimitsHandler : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetOnrampLimits, MyTelegram.Schema.IOnrampLimits>
{
    protected override Task<MyTelegram.Schema.IOnrampLimits> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestGetOnrampLimits obj)
    {
        new RpcError(400, "ONRAMP_PROVIDER_INVALID").ThrowRpcError();
        throw new System.Diagnostics.UnreachableException();
    }
}

