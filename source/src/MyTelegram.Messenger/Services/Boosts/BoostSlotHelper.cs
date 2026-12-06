using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Boosts;

/// <summary>
/// Hands out user boost slots in <c>channel_boosts</c>, the collection <c>premium.getMyBoosts</c> and
/// <c>premium.applyBoost</c> read.
/// </summary>
/// <remarks>
/// A slot not yet applied to a channel carries <c>ChannelId = 0</c> and <c>Date = 0</c>, while keeping
/// <c>Expires</c> set to the subscription or gift expiration so TDLib retains the slot. Slot numbers are
/// 1-based per user (<c>&gt;= 1</c>) because official Android uses <c>slot == 0</c> as its "no free slot"
/// sentinel.
/// See https://corefork.telegram.org/api/boost
/// </remarks>
public static class BoostSlotHelper
{
    public const string CollectionName = "channel_boosts";

    public static async Task GrantAsync(IMongoDatabase mongoDatabase, long userId, int count, long expiresAt, bool gift)
    {
        if (count <= 0)
        {
            return;
        }

        var collection = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        var highest = await collection.Find(Builders<BsonDocument>.Filter.Eq("UserId", userId))
            .Sort(Builders<BsonDocument>.Sort.Descending("Slot"))
            .Limit(1)
            .FirstOrDefaultAsync();
        var highestSlot = highest != null ? BoostDocumentReader.GetInt32(highest, "Slot") : 0;
        var nextSlot = Math.Max(1, highestSlot + 1);

        var expires = (int)Math.Clamp(expiresAt, 0, int.MaxValue);
        var documents = Enumerable.Range(0, count).Select(i => new BsonDocument
        {
            ["_id"] = $"boost-slot-{userId}-{nextSlot + i}-{Guid.NewGuid():N}",
            ["UserId"] = userId,
            ["Slot"] = nextSlot + i,
            ["ChannelId"] = 0L,
            ["Date"] = 0,
            ["Expires"] = expires,
            ["Multiplier"] = 1,
            ["IsSlot"] = true,
            ["SlotOrigin"] = gift ? "gift" : "subscription",
            // Gift on TBoost means "channel directly gifted a subscription", not "slot earned by gifting Premium".
            ["Gift"] = false,
            ["Giveaway"] = false,
            ["Unclaimed"] = false
        });

        await collection.InsertManyAsync(documents);
    }
}
