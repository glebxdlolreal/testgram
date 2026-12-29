using MyTelegram.Messenger.Services.TwoFactor;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Get temporary payment password
/// Possible errors
/// Code Type Description
/// 400 PASSWORD_HASH_INVALID The provided password hash is invalid.
/// 400 SRP_A_INVALID The specified inputCheckPasswordSRP.A value is invalid.
/// 400 TMP_PASSWORD_DISABLED The temporary password is disabled.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.getTmpPassword"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetTmpPasswordHandler(ITwoFactorService twoFactorService)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestGetTmpPassword, MyTelegram.Schema.Account.ITmpPassword>
{
    private const int MinPeriodSeconds = 60;
    private const int MaxPeriodSeconds = 86400;

    protected override async Task<MyTelegram.Schema.Account.ITmpPassword> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestGetTmpPassword obj)
    {
        if (obj.Period < MinPeriodSeconds || obj.Period > MaxPeriodSeconds)
        {
            new RpcError(400, "PERIOD_INVALID").ThrowRpcError();
        }

        var passwordDoc = await twoFactorService.GetPasswordAsync(input.UserId);
        if (passwordDoc == null)
        {
            RpcErrors.RpcErrors400.PasswordHashInvalid.ThrowRpcError();
        }

        if (obj.Password is TInputCheckPasswordSRP srp && srp.A.Length is 0 or > 256)
        {
            RpcErrors.RpcErrors400.SrpAInvalid.ThrowRpcError();
        }

        await twoFactorService.RequireValidSrpAsync(input.UserId, obj.Password);

        var (tmpPassword, validUntil) = await twoFactorService.CreateTmpPasswordAsync(input.UserId, obj.Period);

        return new TTmpPassword
        {
            TmpPassword = tmpPassword,
            ValidUntil = validUntil
        };
    }
}
