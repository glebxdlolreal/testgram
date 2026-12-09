using System.Text.Json;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using MyTelegram.Messenger.Options;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Help;

[BsonIgnoreExtraElements]
internal sealed class UserTermsOfServiceAcceptanceDocument
{
    [BsonId]
    public long UserId { get; set; }

    public string TermsIdJson { get; set; } = string.Empty;
    public int TermsVersion { get; set; }
    public string TermsHash { get; set; } = string.Empty;
    public string TermsKey { get; set; } = string.Empty;
    public int AcceptedAt { get; set; }
}

/// <summary>
/// Accept the new terms of service
/// Possible errors
/// Code Type Description
/// 400 DATA_JSON_INVALID The provided JSON data is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/help.acceptTermsOfService"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class AcceptTermsOfServiceHandler(
    IMongoDatabase mongoDatabase,
    IOptionsMonitor<TermsOfServiceOptions>? tosOptions = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Help.RequestAcceptTermsOfService, IBool>
{
    public const string CollectionName = "user_tos_acceptances";

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Help.RequestAcceptTermsOfService obj)
    {
        var rawJson = obj.Id?.Data;
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            RpcErrors.RpcErrors400.DataJsonInvalid.ThrowRpcError();
        }

        JsonDocument parsed;
        try
        {
            parsed = JsonDocument.Parse(rawJson!);
        }
        catch (JsonException)
        {
            RpcErrors.RpcErrors400.DataJsonInvalid.ThrowRpcError();
            return null!;
        }

        using (parsed)
        {
            if (parsed.RootElement.ValueKind != JsonValueKind.Object)
            {
                RpcErrors.RpcErrors400.DataJsonInvalid.ThrowRpcError();
            }

            var root = parsed.RootElement;
            var configured = tosOptions?.CurrentValue ?? new TermsOfServiceOptions();

            var termsVersion = configured.TermsVersion;
            if (root.TryGetProperty("terms_version", out var versionProp))
            {
                if (versionProp.ValueKind == JsonValueKind.Number && versionProp.TryGetInt32(out var parsedVersion))
                {
                    termsVersion = parsedVersion;
                }
                else
                {
                    RpcErrors.RpcErrors400.DataJsonInvalid.ThrowRpcError();
                }
            }

            var termsHash = root.TryGetProperty("terms_hash", out var hashProp) && hashProp.ValueKind == JsonValueKind.String
                ? hashProp.GetString() ?? string.Empty
                : string.Empty;

            var termsKey = root.TryGetProperty("terms_key", out var keyProp) && keyProp.ValueKind == JsonValueKind.String
                ? keyProp.GetString() ?? configured.TermsKey
                : configured.TermsKey;

            if (input.UserId > 0)
            {
                var doc = new UserTermsOfServiceAcceptanceDocument
                {
                    UserId = input.UserId,
                    TermsIdJson = rawJson!,
                    TermsVersion = termsVersion,
                    TermsHash = termsHash,
                    TermsKey = termsKey,
                    AcceptedAt = CurrentDate
                };

                var collection = mongoDatabase.GetCollection<UserTermsOfServiceAcceptanceDocument>(CollectionName);
                await collection.ReplaceOneAsync(
                    x => x.UserId == input.UserId,
                    doc,
                    new ReplaceOptions { IsUpsert = true });
            }
        }

        return new TBoolTrue();
    }
}
