using System.Security.Cryptography;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Email;
using MyTelegram.Schema.Account;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Send an email verification code.
/// Possible errors
/// Code Type Description
/// 400 EMAIL_INVALID The specified email is invalid.
/// 400 EMAIL_NOT_ALLOWED The specified email cannot be used to complete the operation.
/// 400 EMAIL_NOT_SETUP In order to change the login email with emailVerifyPurposeLoginChange, an existing login email must already be set using emailVerifyPurposeLoginSetup.
/// 400 PHONE_CODE_EMPTY phone_code is missing.
/// 400 PHONE_HASH_EXPIRED An invalid or expired <code>phone_code_hash</code> was provided.
/// 400 PHONE_NUMBER_INVALID The phone number is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.sendVerifyEmailCode"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class SendVerifyEmailCodeHandler(
    IMongoDatabase database,
    IEmailSender emailSender,
    IUserAppService? userAppService = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestSendVerifyEmailCode, MyTelegram.Schema.Account.ISentEmailCode>
{
    protected override async Task<MyTelegram.Schema.Account.ISentEmailCode> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestSendVerifyEmailCode obj)
    {
        var normalizedEmail = obj.Email?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!IsValidEmail(normalizedEmail))
        {
            RpcErrors.RpcErrors400.EmailInvalid.ThrowRpcError();
        }

        string? phoneCodeHash = null;
        switch (obj.Purpose)
        {
            case TEmailVerifyPurposeLoginSetup loginSetup:
                var phoneNumber = loginSetup.PhoneNumber.ToPhoneNumber();
                if (string.IsNullOrEmpty(phoneNumber) || !long.TryParse(phoneNumber, out _))
                {
                    RpcErrors.RpcErrors400.PhoneNumberInvalid.ThrowRpcError();
                }

                if (string.IsNullOrWhiteSpace(loginSetup.PhoneCodeHash))
                {
                    RpcErrors.RpcErrors400.PhoneHashExpired.ThrowRpcError();
                }

                phoneCodeHash = loginSetup.PhoneCodeHash;
                break;

            case TEmailVerifyPurposeLoginChange:
                if (input.UserId == 0)
                {
                    RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
                }

                if (userAppService != null)
                {
                    var user = await userAppService.GetAsync((long?)input.UserId);
                    if (user == null || string.IsNullOrWhiteSpace(user.Email))
                    {
                        RpcErrors.RpcErrors400.EmailNotSetup.ThrowRpcError();
                    }
                }
                break;

            case TEmailVerifyPurposePassport:
                if (input.UserId == 0)
                {
                    RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();
                }
                break;

            default:
                RpcErrors.RpcErrors400.EmailNotAllowed.ThrowRpcError();
                break;
        }

        // CSPRNG 6-digit numeric verification code (100000..999999 inclusive).
        var code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var expireDate = now + 300; // 5 minutes
        var purposeName = obj.Purpose.GetType().Name;

        var collection = database.GetCollection<BsonDocument>("email_verification_codes");
        var doc = new BsonDocument
        {
            ["Email"] = normalizedEmail,
            ["Code"] = code,
            ["Purpose"] = purposeName,
            ["CreatedAt"] = now,
            ["ExpireDate"] = expireDate,
            ["UserId"] = input.UserId,
            ["FailedCount"] = 0
        };
        if (phoneCodeHash != null)
        {
            doc["PhoneCodeHash"] = phoneCodeHash;
        }

        // Scope cleanup strictly by (UserId, Purpose, Email) so one user never deletes another user's pending code.
        var scopeFilter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("UserId", input.UserId),
            Builders<BsonDocument>.Filter.Eq("Purpose", purposeName),
            Builders<BsonDocument>.Filter.Eq("Email", normalizedEmail));
        await collection.DeleteManyAsync(scopeFilter);
        await collection.InsertOneAsync(doc);

        await emailSender.SendVerificationCodeAsync(normalizedEmail, "Testgram Email Verification", code);

        return new TSentEmailCode
        {
            EmailPattern = emailSender.MaskEmail(normalizedEmail),
            Length = 6
        };
    }

    private static bool IsValidEmail(string email)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Any(char.IsWhiteSpace))
        {
            return false;
        }

        var at = email.IndexOf('@');
        if (at <= 0 || at >= email.Length - 1 || email.IndexOf('@', at + 1) >= 0)
        {
            return false;
        }

        var domain = email[(at + 1)..];
        var dot = domain.IndexOf('.');
        return dot > 0 && dot < domain.Length - 1;
    }
}
