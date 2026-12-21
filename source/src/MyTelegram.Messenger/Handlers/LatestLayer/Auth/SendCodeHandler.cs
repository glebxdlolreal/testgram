using System.Security.Cryptography;
using MyTelegram.Messenger.Services.ApiApps;
using MyTelegram.Messenger.Services.TwoFactor;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

/// <summary>
/// Send the verification code for login
/// Possible errors
/// Code Type Description
/// 400 API_ID_INVALID API ID invalid.
/// 400 API_ID_PUBLISHED_FLOOD This API id was published somewhere, you can't use it now.
/// 500 AUTH_RESTART Restart the authorization process.
/// 500 AUTH_RESTART_%d Internal error (debug info %d), please repeat the method call.
/// 400 PHONE_NUMBER_APP_SIGNUP_FORBIDDEN You can't sign up using this app.
/// 400 PHONE_NUMBER_BANNED The provided phone number is banned from telegram.
/// 400 PHONE_NUMBER_FLOOD You asked for the code too many times.
/// 406 PHONE_NUMBER_INVALID The phone number is invalid.
/// 406 PHONE_PASSWORD_FLOOD You have tried logging in too many times.
/// 400 PHONE_PASSWORD_PROTECTED This phone is password protected.
/// 400 SMS_CODE_CREATE_FAILED An error occurred while creating the SMS code.
/// 406 UPDATE_APP_TO_LOGIN Please update your client to login.
/// <para><c>See <a href="https://corefork.telegram.org/method/auth.sendCode"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class SendCodeHandler(
    ICommandBus commandBus,
    IPeerHelper peerHelper,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options,
    IQueryProcessor queryProcessor,
    ICacheManager<FutureAuthTokenCacheItem> cacheManager,
    IHashHelper hashHelper,
    ICountryHelper countryHelper,
    ICacheHelper<long, long> cacheHelper,
    IScheduleAppService scheduleAppService,
    ILayeredService<IAuthorizationConverter> authorizationLayeredService,
    IUserConverterService userConverterService,
    IVerificationCodeGenerator verificationCodeGenerator,
    IEventBus eventBus,
    IApiAppService apiAppService,
    MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard authKeyBindingGuard,
    ITwoFactorService? twoFactorService = null)
    : RpcResultObjectHandler<Schema.Auth.RequestSendCode, Schema.Auth.ISentCode>
{
    private readonly int _maxFutureAuthTokens = 20;

    protected override async Task<ISentCode> HandleCoreAsync(IRequestInput input, RequestSendCode obj)
    {
        // Android:12222222222 Tdesktop:+1 222 222 2222
        var phoneNumber = obj.PhoneNumber.ToPhoneNumber();
        CheckPhoneNumber(phoneNumber);
        var userReadModel = await queryProcessor.ProcessAsync(new GetUserByPhoneNumberQuery(phoneNumber));
        if (userReadModel is { IsDeleted: true })
        {
            userReadModel = null;
        }

        await apiAppService.ValidateAuthAppAsync(
            obj.ApiId,
            obj.ApiHash,
            requireSignUpPermission: userReadModel == null,
            checkPublishedFlood: true);

        if (userReadModel != null &&
            (peerHelper.IsBotUser(userReadModel.UserId) || userReadModel.UserId == MyTelegramConsts.NotificationServiceUserId))
        {
            RpcErrors.RpcErrors400.PhoneNumberInvalid.ThrowRpcError();
        }

        await authKeyBindingGuard.EnsurePhoneLoginAsync(input.PermAuthKeyId, userReadModel?.UserId ?? 0);
        if (userReadModel != null)
        {
            (var sentCode, bool loginSuccess) = await SignInWithFutureAuthTokenAsync(input, obj, userReadModel);
            if (loginSuccess)
            {
                return sentCode!;
            }
        }

        var phoneCodeHash = Guid.NewGuid().ToString("N");
        var timeout = options.CurrentValue.VerificationCodeExpirationSeconds;
        return await SendLoginCodeAsync(userReadModel, input, phoneNumber, phoneCodeHash, timeout);
    }

    private void CheckPhoneNumber(string phoneNumber)
    {
        if (!long.TryParse(phoneNumber, out _))
        {
            RpcErrors.RpcErrors400.PhoneNumberInvalid.ThrowRpcError();
        }

        if (options.CurrentValue.CheckPhoneNumberFormat)
        {
            if (phoneNumber.Length < 5)
            {
                RpcErrors.RpcErrors400.PhoneNumberInvalid.ThrowRpcError();
            }

            var phoneNumberWithoutCountryCode = phoneNumber;
            CountryCodeItem? countryCodeItem = null;
            var maxCountryCodeLength = 4;
            for (int i = 1; i <= maxCountryCodeLength; i++)
            {
                if (countryHelper.TryGetCountryCodeItem(phoneNumber[..i], out countryCodeItem))
                {
                    phoneNumberWithoutCountryCode = phoneNumber[i..];
                    break;
                }
            }

            if (countryCodeItem == null)
            {
                RpcErrors.RpcErrors400.PhoneNumberInvalid.ThrowRpcError();
            }

            var phoneNumberLength = phoneNumberWithoutCountryCode.Length;
            if (countryCodeItem!.PhoneNumberLengths?.Count > 0)
            {
                var isValidPhoneNumber = countryCodeItem.PhoneNumberLengths.Any(p => p == phoneNumberLength);
                if (!isValidPhoneNumber)
                {
                    RpcErrors.RpcErrors400.PhoneNumberInvalid.ThrowRpcError();
                }
            }
        }
    }

    private async Task<ISentCode> SendLoginCodeAsync(
        IUserReadModel? userReadModel,
        IRequestInput input,
        string normalizedPhoneNumber,
        string phoneCodeHash,
        int timeout)
    {
        var code = verificationCodeGenerator.Generate();
        var appCodeId = AppCodeId.Create(normalizedPhoneNumber, phoneCodeHash);
        var userId = userReadModel?.UserId ?? 0;

        var appCodeType = AppCodeType.SignInSmsCode;
        string? loginEmail = null;

        if (userReadModel != null && !await authKeyBindingGuard.IsRevokedAsync(input.PermAuthKeyId))
        {
            var devices = await queryProcessor.ProcessAsync(new GetDeviceByUserIdQuery(userId));
            var hasOtherActiveSession = devices != null &&
                                        devices.Any(d => d.IsActive && d.PermAuthKeyId != input.PermAuthKeyId);

            if (hasOtherActiveSession)
            {
                appCodeType = AppCodeType.SignInAppCode;
            }
            else if (!string.IsNullOrWhiteSpace(userReadModel.Email))
            {
                appCodeType = AppCodeType.SignInEmailCode;
                loginEmail = userReadModel.Email;
            }
        }

        var sendAppCodeCommand = new CreateAppCodeCommand(
            appCodeId,
            input.ToRequestInfo() with { UserId = userId },
            userId,
            normalizedPhoneNumber,
            code,
            phoneCodeHash,
            DateTime.UtcNow.ToTimestamp(),
            loginEmail,
            appCodeType);
        await commandBus.PublishAsync(sendAppCodeCommand);

        ISentCodeType sentCodeType;
        ICodeType? nextType = null;
        switch (appCodeType)
        {
            case AppCodeType.SignInAppCode:
                sentCodeType = new TSentCodeTypeApp { Length = code.Length };
                nextType = new TCodeTypeSms();
                break;

            case AppCodeType.SignInEmailCode:
                sentCodeType = new TSentCodeTypeEmailCode
                {
                    EmailPattern = twoFactorService?.GetRecoveryEmailPattern(loginEmail) ?? loginEmail!,
                    Length = code.Length
                };
                nextType = new TCodeTypeSms();
                break;

            default:
                sentCodeType = new TSentCodeTypeSms { Length = code.Length };
                break;
        }

        return new TSentCode
        {
            Type = sentCodeType,
            PhoneCodeHash = phoneCodeHash,
            NextType = nextType,
            Timeout = timeout
        };
    }

    private async Task<(ISentCode? sentCode, bool loginSuccess)> SignInWithFutureAuthTokenAsync(
        IRequestInput input,
        RequestSendCode obj,
        IUserReadModel userReadModel)
    {
        if (obj.Settings.LogoutTokens?.Count > 0 && !await authKeyBindingGuard.IsRevokedAsync(input.PermAuthKeyId))
        {
            var cacheKeys = obj.Settings.LogoutTokens
                .Take(_maxFutureAuthTokens)
                .Select(p => FutureAuthTokenCacheItem.GetCacheKey(BitConverter.ToString(SHA1.HashData(p.Span)).Replace("-", string.Empty)))
                .ToList();
            var cachedFutureTokens = await cacheManager.GetManyAsync(cacheKeys);
            var matchedToken = cachedFutureTokens.FirstOrDefault(p => p.Value.UserId == userReadModel.UserId);
            if (!string.IsNullOrEmpty(matchedToken.Key))
            {
                await cacheManager.RemoveAsync(matchedToken.Key);

                var hasPassword = userReadModel.HasPassword ||
                                  (twoFactorService != null && await twoFactorService.HasPasswordAsync(userReadModel.UserId));
                if (hasPassword)
                {
                    await authKeyBindingGuard.BeginPasswordLoginAsync(input.PermAuthKeyId, userReadModel.UserId);
                    await eventBus.PublishAsync(new UserSignInSuccessEvent(
                        input.ReqMsgId,
                        input.AuthKeyId,
                        input.PermAuthKeyId,
                        userReadModel.UserId,
                        PasswordState.WaitingForVerify,
                        true));
                    RpcErrors.RpcErrors401.SessionPasswordNeeded.ThrowRpcError();
                    return (null, true);
                }

                await authKeyBindingGuard.ClaimVerifiedOwnershipAsync(input.PermAuthKeyId, userReadModel.UserId);
                var user = userConverterService.ToUser(input, userReadModel, null);
                await eventBus.PublishAsync(new UserSignInSuccessEvent(
                    input.ReqMsgId,
                    input.AuthKeyId,
                    input.PermAuthKeyId,
                    user.Id,
                    PasswordState.None));
                return (new TSentCodeSuccess
                {
                    Authorization = authorizationLayeredService.GetConverter(input.Layer).CreateAuthorization(user)
                }, true);
            }
        }

        return (null, false);
    }
}
