using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

/// <summary>
/// Official apps only, reports that the SMS authentication code wasn't delivered.
/// Possible errors
/// Code Type Description
/// 400 PHONE_NUMBER_INVALID The phone number is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/auth.reportMissingCode"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class ReportMissingCodeHandler(
    IMongoDatabase database,
    ILogger<ReportMissingCodeHandler> logger)
    : RpcResultObjectHandler<MyTelegram.Schema.Auth.RequestReportMissingCode, IBool>
{
    private const string CollectionName = "missing_code_reports";

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Auth.RequestReportMissingCode obj)
    {
        var phoneNumber = obj.PhoneNumber.ToPhoneNumber();
        if (string.IsNullOrEmpty(phoneNumber) || !long.TryParse(phoneNumber, out _))
        {
            RpcErrors.RpcErrors400.PhoneNumberInvalid.ThrowRpcError();
        }

        if (string.IsNullOrWhiteSpace(obj.PhoneCodeHash))
        {
            RpcErrors.RpcErrors400.PhoneCodeHashEmpty.ThrowRpcError();
        }

        var mnc = obj.Mnc?.Trim() ?? string.Empty;
        if (mnc.Length > 32)
        {
            mnc = mnc[..32];
        }

        var doc = new BsonDocument
        {
            ["PhoneNumber"] = phoneNumber,
            ["PhoneCodeHash"] = obj.PhoneCodeHash.Trim(),
            ["Mnc"] = mnc,
            ["UserId"] = input.UserId,
            ["ClientIp"] = input.ClientIp ?? string.Empty,
            ["Date"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };

        await database.GetCollection<BsonDocument>(CollectionName).InsertOneAsync(doc);
        logger.LogInformation("Recorded missing code report for phone {PhoneNumber}, hash {Hash}, mnc {Mnc}",
            phoneNumber, obj.PhoneCodeHash, mnc);

        return new TBoolTrue();
    }
}
