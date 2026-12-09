using MyTelegram.Messenger.Services.Passport;
using MyTelegram.Messenger.Services.TwoFactor;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Initiate a 2FA password reset: can only be used if the user is already logged-in, see <a href="https://corefork.telegram.org/api/srp#password-reset">here for more info »</a>
/// Possible errors
/// Code Type Description
/// 400 PASSWORD_EMPTY The provided password is empty.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.resetPassword"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ResetPasswordHandler(
    ITwoFactorService twoFactorService,
    IObjectMessageSender objectMessageSender,
    IPassportValueStore? passportValueStore = null,
    IPassportErrorStore? passportErrorStore = null,
    IPassportVerificationStore? passportVerificationStore = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestResetPassword, MyTelegram.Schema.Account.IResetPasswordResult>
{
    protected override async Task<MyTelegram.Schema.Account.IResetPasswordResult> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestResetPassword obj)
    {
        var passwordDoc = await twoFactorService.GetPasswordAsync(input.UserId);
        if (passwordDoc == null)
        {
            RpcErrors.RpcErrors400.PasswordEmpty.ThrowRpcError();
        }

        var resetState = await twoFactorService.GetPasswordResetStateAsync(input.UserId);

        if (resetState.HasValue)
        {
            var untilDate = resetState.Value.AddDays(7);
            if (untilDate <= DateTime.UtcNow)
            {
                await twoFactorService.RemovePasswordAsync(input.UserId);
                await twoFactorService.ClearPasswordResetStateAsync(input.UserId);
                if (passportValueStore != null) await passportValueStore.DeleteAllAsync(input.UserId);
                if (passportErrorStore != null) await passportErrorStore.ClearAllAsync(input.UserId);
                if (passportVerificationStore != null) await passportVerificationStore.ClearAsync(input.UserId);
                return new MyTelegram.Schema.Account.TResetPasswordOk();
            }

            return new MyTelegram.Schema.Account.TResetPasswordRequestedWait
            {
                UntilDate = (int)new DateTimeOffset(untilDate).ToUnixTimeSeconds()
            };
        }

        var retryAt = await twoFactorService.GetPasswordResetRetryAtAsync(input.UserId);
        if (retryAt.HasValue && retryAt.Value > DateTime.UtcNow)
        {
            return new MyTelegram.Schema.Account.TResetPasswordFailedWait
            {
                RetryDate = (int)new DateTimeOffset(retryAt.Value).ToUnixTimeSeconds()
            };
        }

        await twoFactorService.StartPasswordResetAsync(input.UserId);
        var pendingUntil = DateTime.UtcNow.AddDays(7);
        var now = DateTime.UtcNow.ToTimestamp();

        // Notify other active sessions so the account owner can cancel an unauthorized 2FA reset.
        var notification = new TUpdateServiceNotification
        {
            InboxDate = now,
            Type = "PasswordResetRequested",
            Message = "A request to reset your Two-Step Verification password was submitted. Your password will be reset in 7 days unless you cancel this request in Settings > Privacy and Security > Two-Step Verification.",
            Media = new TMessageMediaEmpty(),
            Entities = []
        };
        var updates = new TUpdates
        {
            Updates = [notification],
            Users = [],
            Chats = [],
            Date = now,
            Seq = 0
        };
        await objectMessageSender.PushMessageToPeerAsync(
            input.UserId.ToUserPeer(),
            updates,
            excludeAuthKeyId: input.PermAuthKeyId);

        return new MyTelegram.Schema.Account.TResetPasswordRequestedWait
        {
            UntilDate = (int)new DateTimeOffset(pendingUntil).ToUnixTimeSeconds()
        };
    }
}
