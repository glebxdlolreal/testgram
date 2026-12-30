
namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getOnrampAvailability" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ] [Bot ] [Anonymous ]
/// </remarks>
internal sealed class GetOnrampAvailabilityHandler : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetOnrampAvailability, MyTelegram.Schema.IOnrampAvailability>
{
    protected override Task<MyTelegram.Schema.IOnrampAvailability> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestGetOnrampAvailability obj)
    {
        new RpcError(400, "ONRAMP_PROVIDER_INVALID").ThrowRpcError();
        throw new System.Diagnostics.UnreachableException();
    }
}

