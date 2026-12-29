namespace MyTelegram.Messenger.Services.TwoFactor;

internal static class PasswordVerification
{
    // Android retries with fresh account.getPassword parameters only on SRP_ID_INVALID.
    // Once VerifySrpAsync consumes a challenge, a second attempt needs that refresh
    // even when the user has just corrected the password.
    public static async Task RequireValidSrpAsync(this ITwoFactorService service, long userId,
        IInputCheckPasswordSRP? password)
    {
        if (password is not TInputCheckPasswordSRP srp)
        {
            RpcErrors.RpcErrors400.PasswordHashInvalid.ThrowRpcError();
            return;
        }

        if (await service.GetUserIdBySrpIdAsync(srp.SrpId) != userId)
            RpcErrors.RpcErrors400.SrpIdInvalid.ThrowRpcError();

        if (!await service.VerifySrpAsync(userId, srp.SrpId, srp.A.ToArray(), srp.M1.ToArray()))
            RpcErrors.RpcErrors400.PasswordHashInvalid.ThrowRpcError();
    }
}
