using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.TwoFactor;
using MyTelegram.Messenger.Services.Auth;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;
/// <summary>
/// Convert a <a href="https://corefork.telegram.org/api/gifts">collectible gift »</a> to an NFT on the TON blockchain.
/// Possible errors
/// Code Type Description
/// 400 PASSWORD_HASH_INVALID The provided password hash is invalid.
/// 400 PASSWORD_TOO_FRESH_%d The password was modified less than 24 hours ago, try again in %d seconds.
/// 400 SESSION_TOO_FRESH_%d This session was created less than 24 hours ago, try again in %d seconds.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getStarGiftWithdrawalUrl"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetStarGiftWithdrawalUrlHandler(IStarGiftAccessService access, ITwoFactorService twoFactorService,
    ISessionFreshnessChecker freshness, IGiftChainService chain)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetStarGiftWithdrawalUrl, MyTelegram.Schema.Payments.IStarGiftWithdrawalUrl>
{
    protected override async Task<MyTelegram.Schema.Payments.IStarGiftWithdrawalUrl> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestGetStarGiftWithdrawalUrl obj)
    {
        var gift = await ValidateAsync(access, twoFactorService, input, obj.Stargift, obj.TmpPassword, freshness);
        var url = await chain.Withdraw(input, gift, false, true);
        return new MyTelegram.Schema.Payments.TStarGiftWithdrawalUrl { Url = url! };
    }

    internal static async Task<SavedStarGiftDocument> ValidateAsync(IStarGiftAccessService access, ITwoFactorService twoFactorService,
        IRequestInput input, IInputSavedStarGift giftRef, ReadOnlyMemory<byte> tmpPassword,
        ISessionFreshnessChecker freshness)
    {
        var (gift, _) = await access.ResolveSavedAsync(input, giftRef);
        if (!gift.IsUnique)
        {
            StarGiftErrors.NotUnique();
        }

        var password = await twoFactorService.GetPasswordAsync(input.UserId);
        if (password == null)
        {
            RpcErrors.RpcErrors400.PasswordMissing.ThrowRpcError();
        }

        if (tmpPassword.IsEmpty ||
            !await twoFactorService.ValidateTmpPasswordAsync(input.UserId, tmpPassword))
        {
            RpcErrors.RpcErrors400.PasswordHashInvalid.ThrowRpcError();
        }

        await freshness.EnsureMatureAsync(input);
        if (password!.PasswordUpdatedAt is { } changed)
        {
            var seconds = (changed.AddDays(1) - DateTime.UtcNow).TotalSeconds;
            if (seconds > 0)
                RpcErrors.RpcErrors400.PasswordTooFreshX.ThrowRpcError((int)Math.Ceiling(seconds));
        }
        return gift;
    }
}
