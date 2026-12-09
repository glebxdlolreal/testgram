using System.Security.Cryptography;
using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Auth;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Passport;
using MyTelegram.Schema.Account;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Verify an email address.
/// Possible errors
/// Code Type Description
/// 400 CODE_INVALID Code invalid (i.e. from email).
/// 400 EMAIL_VERIFY_EXPIRED The verification email has expired.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.verifyEmail"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class VerifyEmailHandler(
    IMongoDatabase database,
    IPassportVerificationStore passportVerificationStore,
    IOAuthIdTokenVerifier oauthVerifier,
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IUserAppService userAppService,
    IEventBus eventBus,
    IVerificationCodeGenerator verificationCodeGenerator,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestVerifyEmail, MyTelegram.Schema.Account.IEmailVerified>
{
    private const int MaxFailedAttempts = 5;

    protected override async Task<MyTelegram.Schema.Account.IEmailVerified> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestVerifyEmail obj)
    {
        var requestedPurpose = obj.Purpose.GetType().Name;
        var email = await ResolveVerifiedEmailAsync(input.UserId, requestedPurpose, obj.Purpose, obj.Verification);

        if (obj.Purpose is TEmailVerifyPurposeLoginSetup loginSetup)
        {
            var phoneNumber = loginSetup.PhoneNumber.ToPhoneNumber();
            if (string.IsNullOrEmpty(phoneNumber) || !long.TryParse(phoneNumber, out _))
            {
                RpcErrors.RpcErrors400.PhoneNumberInvalid.ThrowRpcError();
            }

            if (string.IsNullOrWhiteSpace(loginSetup.PhoneCodeHash))
            {
                RpcErrors.RpcErrors400.PhoneHashExpired.ThrowRpcError();
            }

            var userReadModel = await queryProcessor.ProcessAsync(new GetUserByPhoneNumberQuery(phoneNumber));
            if (userReadModel is { IsDeleted: true })
            {
                userReadModel = null;
            }

            var targetUserId = input.UserId != 0 ? input.UserId : (userReadModel?.UserId ?? 0);
            if (targetUserId != 0)
            {
                await PersistLoginEmailAsync(targetUserId, email);
            }

            // Issue a real AppCodeAggregate so SendAppCodeEventHandler handles delivery and auth.signIn validates it.
            var phoneCode = verificationCodeGenerator.Generate();
            var phoneCodeHash = Guid.NewGuid().ToString("N");
            var now = DateTime.UtcNow.ToTimestamp();
            var timeout = options.CurrentValue.VerificationCodeExpirationSeconds;
            var codeType = targetUserId != 0 ? AppCodeType.SignInAppCode : AppCodeType.SignInSmsCode;

            var createCommand = new CreateAppCodeCommand(
                AppCodeId.Create(phoneNumber, phoneCodeHash),
                input.ToRequestInfo() with { UserId = targetUserId },
                targetUserId,
                phoneNumber,
                phoneCode,
                phoneCodeHash,
                now,
                email,
                codeType);
            await commandBus.PublishAsync(createCommand);

            return new TEmailVerifiedLogin
            {
                Email = email,
                SentCode = new TSentCode
                {
                    Type = codeType == AppCodeType.SignInAppCode
                        ? new TSentCodeTypeApp { Length = phoneCode.Length }
                        : new TSentCodeTypeSms { Length = phoneCode.Length },
                    PhoneCodeHash = phoneCodeHash,
                    NextType = codeType == AppCodeType.SignInAppCode ? new TCodeTypeSms() : null,
                    Timeout = timeout
                }
            };
        }

        if (obj.Purpose is TEmailVerifyPurposeLoginChange)
        {
            if (input.UserId == 0)
            {
                RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
            }

            await PersistLoginEmailAsync(input.UserId, email);

            return new TEmailVerified
            {
                Email = email
            };
        }

        if (obj.Purpose is TEmailVerifyPurposePassport)
        {
            if (input.UserId == 0)
            {
                RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
            }

            // The address may now be saved as a securePlainEmail.
            // https://corefork.telegram.org/passport/encryption#secureplaindata
            await passportVerificationStore.SetEmailVerifiedAsync(input.UserId, email);

            return new TEmailVerified
            {
                Email = email
            };
        }

        RpcErrors.RpcErrors400.EmailNotAllowed.ThrowRpcError();
        return null!;
    }

    private async Task<string> ResolveVerifiedEmailAsync(
        long userId,
        string requestedPurpose,
        IEmailVerifyPurpose purpose,
        IEmailVerification verification)
    {
        switch (verification)
        {
            case TEmailVerificationGoogle googleVerification:
            {
                var identity = await oauthVerifier.VerifyGoogleIdTokenAsync(googleVerification.Token);
                if (identity == null || !identity.EmailVerified)
                {
                    RpcErrors.RpcErrors400.CodeInvalid.ThrowRpcError();
                }

                return identity!.Email;
            }

            case TEmailVerificationApple appleVerification:
            {
                var identity = await oauthVerifier.VerifyAppleIdTokenAsync(appleVerification.Token);
                if (identity == null || !identity.EmailVerified)
                {
                    RpcErrors.RpcErrors400.CodeInvalid.ThrowRpcError();
                }

                return identity!.Email;
            }

            case TEmailVerificationCode codeVerification:
            {
                if (string.IsNullOrWhiteSpace(codeVerification.Code))
                {
                    RpcErrors.RpcErrors400.CodeInvalid.ThrowRpcError();
                }

                var collection = database.GetCollection<BsonDocument>("email_verification_codes");
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                var filters = new List<FilterDefinition<BsonDocument>>
                {
                    Builders<BsonDocument>.Filter.Eq("UserId", userId),
                    Builders<BsonDocument>.Filter.Eq("Purpose", requestedPurpose)
                };

                if (purpose is TEmailVerifyPurposeLoginSetup loginSetup && !string.IsNullOrWhiteSpace(loginSetup.PhoneCodeHash))
                {
                    filters.Add(Builders<BsonDocument>.Filter.Eq("PhoneCodeHash", loginSetup.PhoneCodeHash));
                }

                var candidates = await collection
                    .Find(Builders<BsonDocument>.Filter.And(filters))
                    .Sort(Builders<BsonDocument>.Sort.Descending("CreatedAt"))
                    .ToListAsync();

                if (candidates.Count == 0)
                {
                    RpcErrors.RpcErrors400.CodeInvalid.ThrowRpcError();
                }

                var submittedBytes = Encoding.UTF8.GetBytes(codeVerification.Code.Trim());
                BsonDocument? matched = null;
                foreach (var candidate in candidates)
                {
                    var storedCode = candidate.GetValue("Code", string.Empty).AsString;
                    var storedBytes = Encoding.UTF8.GetBytes(storedCode);
                    if (CryptographicOperations.FixedTimeEquals(storedBytes, submittedBytes))
                    {
                        matched = candidate;
                        break;
                    }
                }

                if (matched == null)
                {
                    // Increment failure counter on the latest pending code and burn it once exhausted.
                    var latest = candidates[0];
                    var latestId = latest["_id"];
                    var failedCount = latest.TryGetValue("FailedCount", out var fc) && fc.IsNumeric ? fc.ToInt32() + 1 : 1;
                    if (failedCount >= MaxFailedAttempts)
                    {
                        await collection.DeleteOneAsync(Builders<BsonDocument>.Filter.Eq("_id", latestId));
                        RpcErrors.RpcErrors400.EmailVerifyExpired.ThrowRpcError();
                    }
                    else
                    {
                        await collection.UpdateOneAsync(
                            Builders<BsonDocument>.Filter.Eq("_id", latestId),
                            Builders<BsonDocument>.Update.Set("FailedCount", failedCount));
                    }

                    RpcErrors.RpcErrors400.CodeInvalid.ThrowRpcError();
                }

                var matchedId = matched!["_id"];
                var expireDate = matched["ExpireDate"].ToInt64();
                await collection.DeleteOneAsync(Builders<BsonDocument>.Filter.Eq("_id", matchedId));

                if (now > expireDate)
                {
                    RpcErrors.RpcErrors400.EmailVerifyExpired.ThrowRpcError();
                }

                return matched["Email"].AsString;
            }

            default:
                RpcErrors.RpcErrors400.CodeInvalid.ThrowRpcError();
                return string.Empty;
        }
    }

    private async Task PersistLoginEmailAsync(long userId, string email)
    {
        await commandBus.PublishAsync(new UpdateUserLoginEmailCommand(UserId.Create(userId), email));
        userAppService.InvalidateCache(userId);
        await eventBus.PublishAsync(new UserCacheInvalidatedEvent(userId));
    }
}
