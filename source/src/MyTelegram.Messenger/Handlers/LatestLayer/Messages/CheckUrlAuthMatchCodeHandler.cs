using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Check whether a match code matches an OAuth URL authorization request.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.checkUrlAuthMatchCode" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class CheckUrlAuthMatchCodeHandler(IUrlAuthService urlAuthService)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestCheckUrlAuthMatchCode, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestCheckUrlAuthMatchCode obj)
    {
        var matched = await urlAuthService.CheckMatchCodeAsync(input, obj.Url, obj.MatchCode);
        return matched ? new TBoolTrue() : new TBoolFalse();
    }
}
