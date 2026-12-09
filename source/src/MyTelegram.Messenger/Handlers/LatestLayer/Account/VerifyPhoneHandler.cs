using System.Security.Cryptography;
using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Passport;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Verify a phone number for telegram passport.
/// Possible errors
/// Code Type Description
/// 400 PHONE_CODE_EMPTY phone_code is missing.
/// 400 PHONE_CODE_EXPIRED The phone code you provided has expired.
/// 400 PHONE_CODE_INVALID The provided phone code is invalid.
/// 400 PHONE_NUMBER_INVALID The phone number is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.verifyPhone"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class VerifyPhoneHandler(
    IMongoDatabase database,
    IPassportVerificationStore passportVerificationStore)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestVerifyPhone, IBool>
{
    private const int MaxFailedAttempts = 5;

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestVerifyPhone obj)
    {
        var normalizedPhone = obj.PhoneNumber?.ToPhoneNumber() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalizedPhone) || !long.TryParse(normalizedPhone, out _))
        {
            RpcErrors.RpcErrors400.PhoneNumberInvalid.ThrowRpcError();
        }

        if (string.IsNullOrWhiteSpace(obj.PhoneCode))
        {
            RpcErrors.RpcErrors400.PhoneCodeEmpty.ThrowRpcError();
        }

        if (string.IsNullOrWhiteSpace(obj.PhoneCodeHash))
        {
            RpcErrors.RpcErrors400.PhoneCodeHashEmpty.ThrowRpcError();
        }

        var collection = database.GetCollection<BsonDocument>("phone_verification_codes");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Scope strictly by UserId + PhoneCodeHash + PhoneNumber (matching normalized or legacy raw).
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("UserId", input.UserId),
            Builders<BsonDocument>.Filter.Eq("PhoneCodeHash", obj.PhoneCodeHash),
            Builders<BsonDocument>.Filter.Or(
                Builders<BsonDocument>.Filter.Eq("PhoneNumber", normalizedPhone),
                Builders<BsonDocument>.Filter.Eq("PhoneNumber", obj.PhoneNumber)));

        var doc = await collection.Find(filter).FirstOrDefaultAsync();
        if (doc == null)
        {
            RpcErrors.RpcErrors400.PhoneCodeExpired.ThrowRpcError();
        }

        var docId = doc!["_id"];
        var expireDate = doc["ExpireDate"].ToInt64();
        if (now > expireDate)
        {
            await collection.DeleteOneAsync(Builders<BsonDocument>.Filter.Eq("_id", docId));
            RpcErrors.RpcErrors400.PhoneCodeExpired.ThrowRpcError();
        }

        var storedCode = doc.GetValue("Code", string.Empty).AsString;
        var isMatch = CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(storedCode),
            Encoding.UTF8.GetBytes(obj.PhoneCode!.Trim()));

        if (!isMatch)
        {
            var failedCount = doc.TryGetValue("FailedCount", out var fc) && fc.IsNumeric ? fc.ToInt32() + 1 : 1;
            if (failedCount >= MaxFailedAttempts)
            {
                await collection.DeleteOneAsync(Builders<BsonDocument>.Filter.Eq("_id", docId));
                RpcErrors.RpcErrors400.PhoneCodeExpired.ThrowRpcError();
            }
            else
            {
                await collection.UpdateOneAsync(
                    Builders<BsonDocument>.Filter.Eq("_id", docId),
                    Builders<BsonDocument>.Update.Set("FailedCount", failedCount));
                RpcErrors.RpcErrors400.PhoneCodeInvalid.ThrowRpcError();
            }
        }

        await collection.DeleteOneAsync(Builders<BsonDocument>.Filter.Eq("_id", docId));

        // account.verifyPhone exists for Telegram Passport: the number is now allowed to be saved as a
        // securePlainPhone. https://corefork.telegram.org/passport/encryption#secureplaindata
        await passportVerificationStore.SetPhoneVerifiedAsync(input.UserId, obj.PhoneNumber!);

        return new TBoolTrue();
    }
}
