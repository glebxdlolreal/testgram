using MyTelegram.Messenger.Services.Premium;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;
/// <summary>
/// Updates user profile.
/// Possible errors
/// Code Type Description
/// 400 ABOUT_TOO_LONG About string too long.
/// 400 BUSINESS_CONNECTION_INVALID The <code>connection_id</code> passed to the wrapping <a href="https://corefork.telegram.org/api/business">invokeWithBusinessConnection</a> call is invalid.
/// 400 FIRSTNAME_INVALID The first name is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.updateProfile"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class UpdateProfileHandler(ICommandBus commandBus, IPremiumLimitResolver premiumLimitResolver) : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestUpdateProfile, MyTelegram.Schema.IUser>
{
    private const int MaxNameLengthCodePoints = 64;

    protected override async Task<IUser> HandleCoreAsync(IRequestInput input, RequestUpdateProfile obj)
    {
        string? firstName = obj.FirstName;
        if (firstName != null)
        {
            firstName = firstName.Trim();
            if (firstName.Length == 0 || firstName.EnumerateRunes().Count() > MaxNameLengthCodePoints)
            {
                RpcErrors.RpcErrors400.FirstnameInvalid.ThrowRpcError();
            }
        }

        string? lastName = obj.LastName;
        if (lastName != null)
        {
            lastName = lastName.Trim();
            if (lastName.EnumerateRunes().Count() > MaxNameLengthCodePoints)
            {
                lastName = TruncateCodePoints(lastName, MaxNameLengthCodePoints);
            }
        }

        // about_length_limit_default / _premium, counted in code points as tdlib's set_bio does
        // (utf8_length). See https://corefork.telegram.org/api/premium#doubled-limits
        if (!string.IsNullOrEmpty(obj.About) &&
            obj.About.EnumerateRunes().Count() > await premiumLimitResolver.GetLimitAsync(input.UserId, PremiumLimit.AboutLength))
        {
            RpcErrors.RpcErrors400.AboutTooLong.ThrowRpcError();
        }

        var userId = UserId.Create(input.UserId);
        var command = new UpdateProfileCommand(userId, input.ToRequestInfo(), firstName, lastName, obj.About);
        await commandBus.PublishAsync(command);
        return null!;
    }

    private static string TruncateCodePoints(string text, int maxCodePoints)
    {
        var sb = new System.Text.StringBuilder(Math.Min(text.Length, maxCodePoints * 2));
        var count = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (count >= maxCodePoints)
            {
                break;
            }

            sb.Append(rune);
            count++;
        }

        return sb.ToString();
    }
}