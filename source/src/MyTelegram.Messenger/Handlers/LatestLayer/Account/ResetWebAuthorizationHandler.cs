using MyTelegram.Messenger.Services.Auth;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Log out an active web <a href="https://corefork.telegram.org/widgets/login">telegram login</a> session
/// Possible errors
/// Code Type Description
/// 400 HASH_INVALID The provided hash is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.resetWebAuthorization"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ResetWebAuthorizationHandler(
    IWebAuthorizationStore webAuthorizationStore,
    ILogger<ResetWebAuthorizationHandler> logger)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestResetWebAuthorization, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestResetWebAuthorization obj)
    {
        var deleted = await webAuthorizationStore.DeleteByHashAsync(input.UserId, obj.Hash);
        if (!deleted)
        {
            logger.LogWarning("Cannot find web authorization, userId: {UserId}, hash: {Hash}", input.UserId, obj.Hash);
            RpcErrors.RpcErrors400.HashInvalid.ThrowRpcError();
        }

        return new TBoolTrue();
    }
}
