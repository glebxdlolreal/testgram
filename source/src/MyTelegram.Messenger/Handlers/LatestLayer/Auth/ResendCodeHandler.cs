namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

/// <summary>
/// Resend the login code via another medium, the phone code type is determined by the return value of the previous auth.sendCode/auth.resendCode: see <a href="https://corefork.telegram.org/api/auth">login</a> for more info.
/// Possible errors
/// Code Type Description
/// 400 EMAIL_INSTALL_MISSING
/// 400 PHONE_CODE_EMPTY phone_code is missing.
/// 400 PHONE_CODE_EXPIRED The phone code you provided has expired.
/// 400 PHONE_CODE_HASH_EMPTY phone_code_hash is missing.
/// 406 PHONE_NUMBER_INVALID The phone number is invalid.
/// 406 SEND_CODE_UNAVAILABLE Returned when all available options for this type of number were already used (e.g. flash-call, then SMS, then this error might be returned to trigger a second resend).
/// <para><c>See <a href="https://corefork.telegram.org/method/auth.resendCode"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class ResendCodeHandler(
    IQueryProcessor queryProcessor,
    ICommandBus commandBus,
    IVerificationCodeGenerator verificationCodeGenerator,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options,
    ICountryHelper countryHelper)
    : RpcResultObjectHandler<MyTelegram.Schema.Auth.RequestResendCode, MyTelegram.Schema.Auth.ISentCode>
{
    private const int MaxResendsPerHash = 2;

    private enum ResendMedium
    {
        None,
        Sms,
        LoginEmail
    }

    protected override async Task<MyTelegram.Schema.Auth.ISentCode> HandleCoreAsync(IRequestInput input,
        MyTelegram.Schema.Auth.RequestResendCode obj)
    {
        // (1) empty phone code hash.
        if (string.IsNullOrEmpty(obj.PhoneCodeHash))
        {
            RpcErrors.RpcErrors400.PhoneCodeHashEmpty.ThrowRpcError();
        }

        // (2) invalid phone number.
        var phoneNumber = obj.PhoneNumber.ToPhoneNumber();
        CheckPhoneNumber(phoneNumber);

        // (3) missing / expired / canceled App_Code.
        var appCode = await queryProcessor.ProcessAsync(new GetLatestAppCodeQuery(phoneNumber, obj.PhoneCodeHash));
        var now = DateTime.UtcNow.ToTimestamp();
        if (appCode == null || appCode.Expire < now || appCode.Canceled)
        {
            RpcErrors.RpcErrors400.PhoneCodeExpired.ThrowRpcError();
        }

        // (4) a login-email delivery can only be resent when a login email is installed for the App_Code.
        var recordedMedium = ResolveRecordedMedium(appCode!);
        if (recordedMedium == ResendMedium.LoginEmail && string.IsNullOrEmpty(appCode!.Email))
        {
            AuthExtraRpcErrors.EmailInstallMissing.ThrowRpcError();
        }

        // (5) Enforce SEND_CODE_UNAVAILABLE once all available resend attempts for this code hash are exhausted.
        if (appCode!.TotalSentCount >= MaxResendsPerHash)
        {
            RpcErrors.RpcErrors406.SendCodeUnavailable.ThrowRpcError();
        }

        var (medium, nextMedium) = ResolveResendMedium(appCode, recordedMedium);
        if (medium == ResendMedium.None)
        {
            RpcErrors.RpcErrors406.SendCodeUnavailable.ThrowRpcError();
        }

        // (6) publish the resend (keeping the same phone_code_hash) and return a SentCode describing the delivery medium.
        var code = verificationCodeGenerator.Generate();
        var appCodeId = AppCodeId.Create(phoneNumber, obj.PhoneCodeHash);
        await commandBus.PublishAsync(new ResendCodeCommand(
            appCodeId,
            input.ToRequestInfo(),
            code,
            ToAppCodeType(medium),
            now));

        return new TSentCode
        {
            Type = ToSentCodeType(medium, code, appCode.Email),
            PhoneCodeHash = obj.PhoneCodeHash,
            Timeout = options.CurrentValue.VerificationCodeExpirationSeconds,
            NextType = ToCodeType(nextMedium)
        };
    }

    private void CheckPhoneNumber(string phoneNumber)
    {
        if (!long.TryParse(phoneNumber, out _))
        {
            RpcErrors.RpcErrors406.PhoneNumberInvalid.ThrowRpcError();
        }

        if (options.CurrentValue.CheckPhoneNumberFormat)
        {
            if (phoneNumber.Length < 5)
            {
                RpcErrors.RpcErrors406.PhoneNumberInvalid.ThrowRpcError();
            }

            var phoneNumberWithoutCountryCode = phoneNumber;
            CountryCodeItem? countryCodeItem = null;
            var maxCountryCodeLength = 4;
            for (var i = 1; i <= maxCountryCodeLength; i++)
            {
                if (countryHelper.TryGetCountryCodeItem(phoneNumber[..i], out countryCodeItem))
                {
                    phoneNumberWithoutCountryCode = phoneNumber[i..];
                    break;
                }
            }

            var phoneNumberLength = phoneNumberWithoutCountryCode.Length;
            if (countryCodeItem?.PhoneNumberLengths?.Count > 0)
            {
                var isValidPhoneNumber = countryCodeItem.PhoneNumberLengths.Any(p => p == phoneNumberLength);
                if (!isValidPhoneNumber)
                {
                    RpcErrors.RpcErrors406.PhoneNumberInvalid.ThrowRpcError();
                }
            }
        }
    }

    private static ResendMedium ResolveRecordedMedium(IAppCodeReadModel appCode)
    {
        if (appCode.AppCodeType == AppCodeType.SignInEmailCode)
        {
            return ResendMedium.LoginEmail;
        }

        if (appCode.AppCodeType == AppCodeType.SignInAppCode)
        {
            return ResendMedium.Sms;
        }

        return string.IsNullOrEmpty(appCode.Email) ? ResendMedium.Sms : ResendMedium.LoginEmail;
    }

    private static (ResendMedium medium, ResendMedium next) ResolveResendMedium(
        IAppCodeReadModel appCode,
        ResendMedium recordedMedium)
    {
        // Escalate App -> SMS, or resend via recorded SMS / LoginEmail (when not yet exhausted).
        if (appCode.AppCodeType == AppCodeType.SignInAppCode)
        {
            return (ResendMedium.Sms, ResendMedium.None);
        }

        return recordedMedium switch
        {
            ResendMedium.LoginEmail => (ResendMedium.LoginEmail, ResendMedium.None),
            ResendMedium.Sms => (ResendMedium.Sms, ResendMedium.None),
            _ => (ResendMedium.None, ResendMedium.None)
        };
    }

    private static AppCodeType ToAppCodeType(ResendMedium medium)
    {
        return medium == ResendMedium.LoginEmail ? AppCodeType.SignInEmailCode : AppCodeType.SignInSmsCode;
    }

    private static ISentCodeType ToSentCodeType(ResendMedium medium, string code, string? email)
    {
        if (medium == ResendMedium.LoginEmail)
        {
            return new TSentCodeTypeEmailCode
            {
                EmailPattern = email ?? string.Empty,
                Length = code.Length
            };
        }

        return new TSentCodeTypeSms
        {
            Length = code.Length
        };
    }

    private static ICodeType? ToCodeType(ResendMedium medium)
    {
        return medium == ResendMedium.Sms ? new TCodeTypeSms() : null;
    }
}
