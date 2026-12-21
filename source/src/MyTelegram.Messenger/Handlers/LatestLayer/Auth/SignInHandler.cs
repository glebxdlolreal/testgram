using MyTelegram.Messenger.Services.Auth;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

/// <summary>
/// Signs in a user with a validated phone number.
/// Possible errors
/// Code Type Description
/// 500 AUTH_RESTART Restart the authorization process.
/// 400 PHONE_CODE_EMPTY phone_code is missing.
/// 400 PHONE_CODE_EXPIRED The phone code you provided has expired.
/// 400 PHONE_CODE_INVALID The provided phone code is invalid.
/// 406 PHONE_NUMBER_INVALID The phone number is invalid.
/// 400 PHONE_NUMBER_UNOCCUPIED The phone number is not yet being used.
/// 500 SIGN_IN_FAILED Failure while signing in.
/// 406 UPDATE_APP_TO_LOGIN Please update your client to login.
/// 420 FLOOD_WAIT_X A wait of X seconds is required.
/// <para><c>See <a href="https://corefork.telegram.org/method/auth.signIn"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class SignInHandler(
    ICommandBus commandBus,
    ILogger<SignInHandler> logger,
    IQueryProcessor queryProcessor,
    StackExchange.Redis.IConnectionMultiplexer redis,
    IAuthKeyBindingGuard authKeyBindingGuard,
    IOAuthIdTokenVerifier? oauthVerifier = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Auth.RequestSignIn, MyTelegram.Schema.Auth.IAuthorization>
{
    private const int MaxAttemptsPerMinute = 5;
    private const int MaxAttemptsPerHour = 20;

    protected override async Task<MyTelegram.Schema.Auth.IAuthorization> HandleCoreAsync(IRequestInput input, RequestSignIn obj)
    {
        var phoneNumber = obj.PhoneNumber.ToPhoneNumber();
        if (string.IsNullOrEmpty(phoneNumber) || !long.TryParse(phoneNumber, out _))
        {
            RpcErrors.RpcErrors406.PhoneNumberInvalid.ThrowRpcError();
        }

        if (string.IsNullOrWhiteSpace(obj.PhoneCodeHash))
        {
            RpcErrors.RpcErrors400.PhoneCodeHashEmpty.ThrowRpcError();
        }

        // Rate limiting by phone number
        await LoginAttemptLimit.CheckAsync(redis, input.PermAuthKeyId, "signin", 10, 3600);
        await CheckRateLimitAsync(phoneNumber);

        var userId = 0L;
        var userReadModel = await queryProcessor.ProcessAsync(new GetUserByPhoneNumberQuery(phoneNumber), default);
        if (userReadModel is { IsDeleted: true })
        {
            userReadModel = null;
        }

        if (userReadModel == null)
        {
            logger.LogInformation("Phone number: {PhoneNumber} does not exist, sign up required", phoneNumber);
        }
        else
        {
            userId = userReadModel.UserId;
        }

        await authKeyBindingGuard.EnsurePhoneLoginAsync(input.PermAuthKeyId, userId);

        if (await authKeyBindingGuard.IsRevokedAsync(input.PermAuthKeyId))
        {
            var code = await queryProcessor.ProcessAsync(new GetLatestAppCodeQuery(phoneNumber, obj.PhoneCodeHash));
            if (obj.EmailVerification != null || code?.AppCodeType != AppCodeType.SignInSmsCode ||
                code.UserId != userId || userId <= 0)
                RpcErrors.RpcErrors400.PhoneCodeInvalid.ThrowRpcError();
        }

        string codeToVerify;
        if (obj.EmailVerification != null)
        {
            codeToVerify = await ResolveEmailVerificationCodeAsync(phoneNumber, obj.PhoneCodeHash, userReadModel, obj.EmailVerification);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(obj.PhoneCode))
            {
                RpcErrors.RpcErrors400.PhoneCodeEmpty.ThrowRpcError();
            }

            codeToVerify = obj.PhoneCode!;
        }

        var command = new CheckSignInCodeCommand(
            AppCodeId.Create(phoneNumber, obj.PhoneCodeHash),
            input.ToRequestInfo() with { UserId = userId },
            codeToVerify,
            userId);
        await commandBus.PublishAsync(command);
        return null!;
    }

    private async Task<string> ResolveEmailVerificationCodeAsync(
        string phoneNumber,
        string phoneCodeHash,
        IUserReadModel? userReadModel,
        IEmailVerification emailVerification)
    {
        switch (emailVerification)
        {
            case TEmailVerificationCode emailCode:
                if (string.IsNullOrWhiteSpace(emailCode.Code))
                {
                    RpcErrors.RpcErrors400.CodeInvalid.ThrowRpcError();
                }

                return emailCode.Code;

            case TEmailVerificationGoogle googleVerification:
                return await VerifyOAuthEmailForSignInAsync(
                    phoneNumber,
                    phoneCodeHash,
                    userReadModel,
                    () => oauthVerifier == null
                        ? Task.FromResult<OAuthVerifiedIdentity?>(null)
                        : oauthVerifier.VerifyGoogleIdTokenAsync(googleVerification.Token));

            case TEmailVerificationApple appleVerification:
                return await VerifyOAuthEmailForSignInAsync(
                    phoneNumber,
                    phoneCodeHash,
                    userReadModel,
                    () => oauthVerifier == null
                        ? Task.FromResult<OAuthVerifiedIdentity?>(null)
                        : oauthVerifier.VerifyAppleIdTokenAsync(appleVerification.Token));

            default:
                RpcErrors.RpcErrors400.CodeInvalid.ThrowRpcError();
                return string.Empty;
        }
    }

    private async Task<string> VerifyOAuthEmailForSignInAsync(
        string phoneNumber,
        string phoneCodeHash,
        IUserReadModel? userReadModel,
        Func<Task<OAuthVerifiedIdentity?>> verifyAsync)
    {
        var identity = await verifyAsync();
        if (identity == null || !identity.EmailVerified)
        {
            RpcErrors.RpcErrors400.CodeInvalid.ThrowRpcError();
        }

        var appCode = await queryProcessor.ProcessAsync(new GetLatestAppCodeQuery(phoneNumber, phoneCodeHash));
        var now = DateTime.UtcNow.ToTimestamp();
        if (appCode == null || appCode.Expire < now || appCode.Canceled)
        {
            RpcErrors.RpcErrors400.PhoneCodeExpired.ThrowRpcError();
        }

        var expectedEmail = !string.IsNullOrWhiteSpace(appCode!.Email)
            ? appCode.Email
            : userReadModel?.Email;
        if (string.IsNullOrWhiteSpace(expectedEmail) ||
            !string.Equals(expectedEmail.Trim(), identity!.Email.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            RpcErrors.RpcErrors400.EmailNotAllowed.ThrowRpcError();
        }

        // OAuth identity matched the account's verified login email; hand the stored code to AppCodeAggregate
        // so the standard SignInSaga (including 2FA enforcement and device authorization) completes normally.
        return appCode.Code;
    }

    private async Task CheckRateLimitAsync(string phoneNumber)
    {
        var db = redis.GetDatabase();

        // Check per-minute limit
        var keyMinute = $"ratelimit:signin:minute:{phoneNumber}";
        var countMinute = await db.StringIncrementAsync(keyMinute);
        if (countMinute == 1)
        {
            await db.KeyExpireAsync(keyMinute, TimeSpan.FromMinutes(1));
        }

        if (countMinute > MaxAttemptsPerMinute)
        {
            var ttl = await db.KeyTimeToLiveAsync(keyMinute);
            var waitSeconds = Math.Max(1, (int)(ttl?.TotalSeconds ?? 60));
            logger.LogWarning("Rate limit exceeded for phone {Phone}: {Count} attempts in 1 minute", phoneNumber, countMinute);
            RpcErrors.RpcErrors420.FloodWaitX.ThrowRpcError(waitSeconds);
        }

        // Check per-hour limit
        var keyHour = $"ratelimit:signin:hour:{phoneNumber}";
        var countHour = await db.StringIncrementAsync(keyHour);
        if (countHour == 1)
        {
            await db.KeyExpireAsync(keyHour, TimeSpan.FromHours(1));
        }

        if (countHour > MaxAttemptsPerHour)
        {
            var ttl = await db.KeyTimeToLiveAsync(keyHour);
            var waitSeconds = Math.Max(1, (int)(ttl?.TotalSeconds ?? 3600));
            logger.LogWarning("Rate limit exceeded for phone {Phone}: {Count} attempts in 1 hour", phoneNumber, countHour);
            RpcErrors.RpcErrors420.FloodWaitX.ThrowRpcError(waitSeconds);
        }
    }
}
