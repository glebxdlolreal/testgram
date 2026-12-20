using MyTelegram.Messenger.Services.AccountDeletion;
namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

/// <summary>
/// Registers a validated phone number in the system.
/// Possible errors
/// 420 FLOOD_WAIT_X The number is temporarily reserved after account deletion.
/// Code Type Description
/// 400 FIRSTNAME_INVALID The first name is invalid.
/// 400 LASTNAME_INVALID The last name is invalid.
/// 400 PHONE_CODE_EMPTY phone_code is missing.
/// 400 PHONE_CODE_EXPIRED The phone code you provided has expired.
/// 400 PHONE_CODE_INVALID The provided phone code is invalid.
/// 400 PHONE_NUMBER_FLOOD You asked for the code too many times.
/// 406 PHONE_NUMBER_INVALID The phone number is invalid.
/// 400 PHONE_NUMBER_OCCUPIED The phone number is already in use.
/// <para><c>See <a href="https://corefork.telegram.org/method/auth.signUp"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class SignUpHandler(ICommandBus commandBus, IRandomHelper randomHelper, IQueryProcessor queryProcessor,
    IRegistrationCooldown cooldown, MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard authKeyBindingGuard)
    : RpcResultObjectHandler<MyTelegram.Schema.Auth.RequestSignUp, MyTelegram.Schema.Auth.IAuthorization>
{
    private const int MaxNameLength = 64;

    protected override async Task<MyTelegram.Schema.Auth.IAuthorization> HandleCoreAsync(IRequestInput input, RequestSignUp obj)
    {
        if (string.IsNullOrEmpty(obj.PhoneCodeHash))
        {
            RpcErrors.RpcErrors400.PhoneCodeEmpty.ThrowRpcError();
        }

        var firstName = obj.FirstName?.Trim();
        if (string.IsNullOrEmpty(firstName) || firstName.Length > MaxNameLength)
        {
            RpcErrors.RpcErrors400.FirstnameInvalid.ThrowRpcError();
        }

        var lastName = obj.LastName?.Trim();
        if (lastName?.Length > MaxNameLength)
        {
            RpcErrors.RpcErrors400.LastnameInvalid.ThrowRpcError();
        }

        var phoneNumber = obj.PhoneNumber.ToPhoneNumber();
        var userReadModel = await queryProcessor.ProcessAsync(new GetUserByPhoneNumberQuery(phoneNumber));
        if (userReadModel is { IsDeleted: true })
        {
            userReadModel = null;
        }

        if (userReadModel != null)
        {
            RpcErrors.RpcErrors400.PhoneNumberOccupied.ThrowRpcError();
        }

        await cooldown.EnsureAvailableAsync(phoneNumber);

        // A prior login attempt can leave a transport user on an otherwise unbound key.
        // Registration requires a live, unowned key; the saga allocates the new user ID.
        await authKeyBindingGuard.EnsureAlternativeLoginAsync(input.PermAuthKeyId, 0);

        var command = new CheckSignUpCodeCommand(
            AppCodeId.Create(phoneNumber, obj.PhoneCodeHash),
            input.ToRequestInfo() with { UserId = 0 },
            0,
            obj.PhoneCodeHash,
            randomHelper.NextInt64(),
            phoneNumber,
            firstName!,
            lastName,
            obj.NoJoinedNotifications);
        await commandBus.PublishAsync(command);
        return null!;
    }
}
