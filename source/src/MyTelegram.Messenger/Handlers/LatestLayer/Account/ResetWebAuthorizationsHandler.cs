using MyTelegram.Messenger.Services.Auth;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Reset all active web <a href="https://corefork.telegram.org/widgets/login">telegram login</a> sessions
/// <para><c>See <a href="https://corefork.telegram.org/method/account.resetWebAuthorizations"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ResetWebAuthorizationsHandler(IWebAuthorizationStore webAuthorizationStore)
    : RpcResultObjectHandler<Schema.Account.RequestResetWebAuthorizations, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        Schema.Account.RequestResetWebAuthorizations obj)
    {
        await webAuthorizationStore.DeleteAllByUserIdAsync(input.UserId);
        return new TBoolTrue();
    }
}
