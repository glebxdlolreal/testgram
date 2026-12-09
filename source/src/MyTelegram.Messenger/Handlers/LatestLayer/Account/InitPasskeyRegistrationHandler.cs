using MyTelegram.Messenger.Services.Passkey;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Initialize passkey registration
/// Possible errors
/// Code Type Description
/// 400 PASSKEYS_TOO_MUCH The user already has the maximum number of passkeys registered.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.initPasskeyRegistration"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class InitPasskeyRegistrationHandler(
    IPasskeyService passkeyService,
    IUserAppService userAppService)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestInitPasskeyRegistration, MyTelegram.Schema.Account.IPasskeyRegistrationOptions>, IObjectHandler
{
    protected override async Task<MyTelegram.Schema.Account.IPasskeyRegistrationOptions> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestInitPasskeyRegistration obj)
    {
        var user = await userAppService.GetAsync(input.UserId);
        var userName = user?.UserName ?? user?.FirstName ?? input.UserId.ToString();
        try
        {
            var json = await passkeyService.CreateRegistrationOptionsAsync(input.UserId, userName);
            return new TPasskeyRegistrationOptions { Options = new TDataJSON { Data = json } };
        }
        catch (PasskeyLimitExceededException)
        {
            new RpcError(400, "PASSKEYS_TOO_MUCH").ThrowRpcError();
            return null!;
        }
    }
}
