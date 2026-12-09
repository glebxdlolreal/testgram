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

        if (obj.Password is not TInputCheckPasswordSRP srp)
        {
            RpcErrors.RpcErrors400.PasswordHashInvalid.ThrowRpcError();
            return null!;
        }

        if (srp.A.Length == 0 || srp.A.Length > 256)
        {
            RpcErrors.RpcErrors400.SrpAInvalid.ThrowRpcError();
        }

        var ok = await twoFactorService.VerifySrpAsync(input.UserId, srp.SrpId, srp.A.ToArray(), srp.M1.ToArray());
        if (!ok)
        {
            RpcErrors.RpcErrors400.PasswordHashInvalid.ThrowRpcError();
        }

        var (tmpPassword, validUntil) = await twoFactorService.CreateTmpPasswordAsync(input.UserId, obj.Period);

        return new TTmpPassword
        {
            TmpPassword = tmpPassword,
            ValidUntil = validUntil
        };
    }
}
