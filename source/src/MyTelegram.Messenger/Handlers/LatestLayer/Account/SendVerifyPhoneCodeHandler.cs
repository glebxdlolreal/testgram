using System.Security.Cryptography;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Schema.Auth;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Send the verification phone code for telegram passport.
/// Possible errors
/// Code Type Description
/// 400 PHONE_NUMBER_INVALID The phone number is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.sendVerifyPhoneCode"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SendVerifyPhoneCodeHandler(
    IMongoDatabase database,
    IBotCodeQueue botCodeQueue,
    ILogger<SendVerifyPhoneCodeHandler> logger)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestSendVerifyPhoneCode, MyTelegram.Schema.Auth.ISentCode>
{
    private const int CodeLength = 5;
    private const int TimeoutSeconds = 300;

    protected override async Task<MyTelegram.Schema.Auth.ISentCode> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestSendVerifyPhoneCode obj)
    {
        var normalizedPhone = obj.PhoneNumber?.ToPhoneNumber() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalizedPhone) || !long.TryParse(normalizedPhone, out _))
        {
            RpcErrors.RpcErrors400.PhoneNumberInvalid.ThrowRpcError();
        }

        // CSPRNG 5-digit numeric verification code (10000..99999 inclusive).
        var code = RandomNumberGenerator.GetInt32(10000, 100000).ToString();
        var phoneCodeHash = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var expireDate = now + TimeoutSeconds;

        var collection = database.GetCollection<BsonDocument>("phone_verification_codes");

        // Scope cleanup strictly by (UserId, PhoneNumber) so one user cannot wipe another user's pending code.
        var scopeFilter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("UserId", input.UserId),
            Builders<BsonDocument>.Filter.Eq("PhoneNumber", normalizedPhone));
        await collection.DeleteManyAsync(scopeFilter);
        await collection.InsertOneAsync(new BsonDocument
        {
            ["PhoneNumber"] = normalizedPhone,
            ["RawPhoneNumber"] = obj.PhoneNumber,
            ["Code"] = code,
            ["PhoneCodeHash"] = phoneCodeHash,
            ["CreatedAt"] = now,
            ["ExpireDate"] = expireDate,
            ["UserId"] = input.UserId,
            ["FailedCount"] = 0
        });

        if (botCodeQueue.Enabled)
        {
            await botCodeQueue.PublishAsync(obj.PhoneNumber!, code, expireDate);
        }
        else
        {
            logger.LogInformation("Phone verification code generated for user {UserId}, phone {Phone} (delivery disabled)",
                input.UserId, normalizedPhone);
        }

        return new TSentCode
        {
            Type = new TSentCodeTypeSms { Length = CodeLength },
            PhoneCodeHash = phoneCodeHash,
            Timeout = TimeoutSeconds
        };
    }
}
