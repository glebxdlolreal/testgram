using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.TwoFactor;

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
/// Exporting needs Fragment and the TON blockchain, which this deployment does not have. The request
/// is validated exactly like on Telegram (ownership, 2FA password) and then refused honestly; since
/// <c>can_export_at</c> is never advertised, official clients do not offer the action at all.
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetStarGiftWithdrawalUrlHandler(IStarGiftAccessService access, ITwoFactorService twoFactorService)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetStarGiftWithdrawalUrl, MyTelegram.Schema.Payments.IStarGiftWithdrawalUrl>
{
    protected override async Task<MyTelegram.Schema.Payments.IStarGiftWithdrawalUrl> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestGetStarGiftWithdrawalUrl obj)
    {
        await ValidateAsync(access, twoFactorService, input, obj.Stargift, obj.TmpPassword);
        RpcErrors.RpcErrors400.Unsupported.ThrowRpcError();
        return null!;
    }

    internal static async Task ValidateAsync(IStarGiftAccessService access, ITwoFactorService twoFactorService,
        IRequestInput input, IInputSavedStarGift giftRef, ReadOnlyMemory<byte> tmpPassword)
    {
        var (gift, _) = await access.ResolveSavedAsync(input, giftRef);
        if (!gift.IsUnique)
        {
            StarGiftErrors.NotUnique();
        }

        if (await twoFactorService.GetPasswordAsync(input.UserId) == null)
        {
            RpcErrors.RpcErrors400.PasswordMissing.ThrowRpcError();
        }

        if (tmpPassword.IsEmpty ||
            !await twoFactorService.ValidateTmpPasswordAsync(input.UserId, tmpPassword))
        {
            RpcErrors.RpcErrors400.PasswordHashInvalid.ThrowRpcError();
        }
    }
}
