using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.QueryHandlers.MongoDB.Messaging;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Services.Feed;

internal interface IFeedSponsoredStore
{
    Task<IReadOnlyCollection<ISponsoredMessage>> GetAsync(long userId, bool forYou, bool premium, int now, int max,
        CancellationToken cancellationToken = default);
    Task<bool> IsIssuedAsync(long userId, ReadOnlyMemory<byte> randomId, int now,
        CancellationToken cancellationToken = default);
    Task RecordReportAsync(long userId, ReadOnlyMemory<byte> randomId, string option, int now,
        CancellationToken cancellationToken = default);
}

internal sealed class FeedSponsoredStore(IMongoDatabase database, IOptions<FeedQueryOptions> options) : IFeedSponsoredStore, ITransientDependency
{
    private const string Campaigns = "feed_sponsored";
    private const string Impressions = "feed_sponsored_impressions";

    public async Task<IReadOnlyCollection<ISponsoredMessage>> GetAsync(long userId, bool forYou, bool premium, int now, int max,
        CancellationToken cancellationToken = default)
    {
        if (max <= 0 || premium && !options.Value.SponsoredServeToPremium) return [];
        var impressions = database.GetCollection<BsonDocument>(Impressions);
        var hourlyLimit = Math.Clamp(options.Value.SponsoredMaxPerHour, 1, 100);
        var userAndHour = Builders<BsonDocument>.Filter.Eq("user_id", userId) &
                          Builders<BsonDocument>.Filter.Gte("issued_at", now - 3_600);
        if (await impressions.CountDocumentsAsync(userAndHour, cancellationToken: cancellationToken) >= hourlyLimit)
            return [];

        var cooldownSeconds = Math.Clamp(options.Value.SponsoredCooldownSeconds, 0, 30 * 24 * 60 * 60);
        var recentImpressions = await impressions.Find(
                Builders<BsonDocument>.Filter.Eq("user_id", userId) &
                Builders<BsonDocument>.Filter.Gte("issued_at", now - cooldownSeconds))
            .Project(Builders<BsonDocument>.Projection.Include("campaign_id"))
            .ToListAsync(cancellationToken);
        var recentlyShown = recentImpressions.Where(row => row.TryGetValue("campaign_id", out var id) && !id.IsBsonNull)
            .Select(row => row["campaign_id"]).ToHashSet();
        var filter = Builders<BsonDocument>.Filter.Eq("enabled", true) &
                     Builders<BsonDocument>.Filter.Eq("for_you", forYou) &
                     (Builders<BsonDocument>.Filter.Exists("start_date", false) |
                      Builders<BsonDocument>.Filter.Lte("start_date", now)) &
                     (Builders<BsonDocument>.Filter.Exists("end_date", false) |
                      Builders<BsonDocument>.Filter.Gt("end_date", now));
        filter &= premium
            // Premium users receive only campaigns targeted to them; regular users never receive targeted campaigns.
            // This branch is unreachable while SponsoredServeToPremium is false, its default.
            ? Builders<BsonDocument>.Filter.Eq("premium_only", true)
            : Builders<BsonDocument>.Filter.Exists("premium_only", false) |
              Builders<BsonDocument>.Filter.Eq("premium_only", false);
        if (recentlyShown.Count > 0)
            filter &= Builders<BsonDocument>.Filter.Nin("_id", recentlyShown);
        var rows = await database.GetCollection<BsonDocument>(Campaigns).Find(filter)
            .SortByDescending(x => x["_id"]).Limit(500).ToListAsync(cancellationToken);
        var result = new List<ISponsoredMessage>(max);
        foreach (var row in rows)
        {
            var id = row.GetValue("_id", BsonNull.Value);
            if ((!id.IsObjectId && !id.IsString) ||
                !TryGetNonEmptyString(row, "url", out _) ||
                !TryGetNonEmptyString(row, "title", out _) ||
                !TryGetNonEmptyString(row, "text", out _) ||
                !TryGetNonEmptyString(row, "button_text", out _) ||
                !FeedBsonValues.TryGetInt64(row.GetValue("impressions_limit", 0), out var limit)) continue;
            var impressionFilter = Builders<BsonDocument>.Filter.Eq("_id", id) &
                (limit <= 0
                    ? Builders<BsonDocument>.Filter.Empty
                    : Builders<BsonDocument>.Filter.Exists("impressions", false) |
                      Builders<BsonDocument>.Filter.Lt("impressions", limit));
            var updated = await database.GetCollection<BsonDocument>(Campaigns).FindOneAndUpdateAsync(
                impressionFilter, Builders<BsonDocument>.Update.Inc("impressions", 1),
                new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After }, cancellationToken);
            if (updated == null) continue;

            var randomId = RandomNumberGenerator.GetBytes(16);
            await database.GetCollection<BsonDocument>(Impressions).InsertOneAsync(new BsonDocument
            {
                ["_id"] = Convert.ToHexString(randomId),
                ["user_id"] = userId,
                ["random_id"] = new BsonBinaryData(randomId),
                ["campaign_id"] = id,
                ["issued_at"] = now
            }, cancellationToken: cancellationToken);
            result.Add(ToSponsoredMessage(updated, randomId));
            if (result.Count == max) break;
        }
        return result;
    }

    public async Task<bool> IsIssuedAsync(long userId, ReadOnlyMemory<byte> randomId, int now,
        CancellationToken cancellationToken = default)
    {
        var row = await database.GetCollection<BsonDocument>(Impressions).Find(
            Builders<BsonDocument>.Filter.Eq("random_id", new BsonBinaryData(randomId.ToArray())) &
            Builders<BsonDocument>.Filter.Eq("user_id", userId)).FirstOrDefaultAsync(cancellationToken);
        return row != null && row.GetValue("issued_at", 0).ToInt32() >= now - 86_400;
    }

    public async Task RecordReportAsync(long userId, ReadOnlyMemory<byte> randomId, string option, int now,
        CancellationToken cancellationToken = default)
    {
        var bsonRandomId = new BsonBinaryData(randomId.ToArray());
        await database.GetCollection<BsonDocument>(Impressions).UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("random_id", bsonRandomId),
            Builders<BsonDocument>.Update.Set("reported", true).Set("option", option).Set("reported_at", now),
            cancellationToken: cancellationToken);
        await database.GetCollection<BsonDocument>("sponsored_message_events").InsertOneAsync(new BsonDocument
        {
            ["UserId"] = userId,
            ["Kind"] = "report",
            ["AdKind"] = "Feed",
            ["RandomId"] = bsonRandomId,
            ["Option"] = option,
            ["Date"] = now
        }, cancellationToken: cancellationToken);
    }

    private static ISponsoredMessage ToSponsoredMessage(BsonDocument row, byte[] randomId)
    {
        TryGetNonEmptyString(row, "url", out var url);
        TryGetNonEmptyString(row, "title", out var title);
        TryGetNonEmptyString(row, "text", out var text);
        TryGetNonEmptyString(row, "button_text", out var buttonText);
        return new TSponsoredMessage
        {
            CanReport = true,
            RandomId = randomId,
            Url = url,
            Title = title,
            Message = text,
            Entities = ReadEntities(row.GetValue("entities", BsonNull.Value)),
            ButtonText = buttonText,
            SponsorInfo = row.TryGetValue("sponsor_info", out var sponsor) && sponsor.IsString ? sponsor.AsString : null,
            AdditionalInfo = row.TryGetValue("additional_info", out var info) && info.IsString ? info.AsString : null
        };
    }

    private static bool TryGetNonEmptyString(BsonDocument row, string name, out string value)
    {
        value = string.Empty;
        if (!row.TryGetValue(name, out var field) || !field.IsString || string.IsNullOrWhiteSpace(field.AsString))
            return false;
        value = field.AsString;
        return true;
    }

    private static TVector<IMessageEntity>? ReadEntities(BsonValue value)
    {
        if (!value.IsBsonBinaryData) return null;
        try { return value.AsBsonBinaryData.Bytes.ToTObject<TVector<IMessageEntity>>(); }
        catch { return null; }
    }
}
