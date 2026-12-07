using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Decline an OAuth URL authorization request.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.declineUrlAuth" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class DeclineUrlAuthHandler(IUrlAuthService urlAuthService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestDeclineUrlAuth, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestDeclineUrlAuth obj)
    {
        var result = await urlAuthService.DeclineAsync(input, obj.Url);
        return result ? new TBoolTrue() : new TBoolFalse();
    }
}
