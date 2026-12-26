using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Stickers;

namespace MyTelegram.Messenger.Services.Impl;

/// <summary>
/// Reads the "reactions" collection. Documents are seeded by scripts/seed_reactions.py and carry
/// Reaction, Order, Inactive and Premium fields.
/// </summary>
public class ReactionListAppService(IMongoDatabase database) : IReactionListAppService, ITransientDependency
{
    private const string CollectionName = "reactions";

    public async Task<List<IReaction>> GetActiveEmojiReactionsAsync(int limit)
    {
        var collection = database.GetCollection<BsonDocument>(CollectionName);
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Ne("Inactive", true),
            Builders<BsonDocument>.Filter.Ne("Premium", true));
        var sort = Builders<BsonDocument>.Sort.Ascending("Order");

        var docs = await collection.Find(filter).Sort(sort).Limit(limit).ToListAsync();

        return docs
            .Where(d => d.TryGetValue("Reaction", out var r) && r.IsString && r.AsString.Length > 0)
            .Select(d => (IReaction)new TReactionEmoji { Emoticon = d["Reaction"].AsString })
            .ToList();
    }

    public async Task<bool> AreKnownEmoticonsAsync(IEnumerable<string> emoticons)
    {
        var values = emoticons.ToList();
        if (values.Count == 0)
        {
            return true;
        }

        var requested = values.Select(ReactionKey.Normalize).ToHashSet(StringComparer.Ordinal);
        var filter = Builders<BsonDocument>.Filter;
        var match = filter.Ne("Inactive", true);
        if (!requested.Any(value => value.Contains('\u200D')))
        {
            var variants = requested.Concat(requested.Select(value => value + "\uFE0F"));
            match &= filter.In("Reaction", variants);
        }

        var active = await database.GetCollection<BsonDocument>(CollectionName)
            .Find(match)
            .Project(Builders<BsonDocument>.Projection.Include("Reaction"))
            .ToListAsync();
        return requested.IsSubsetOf(active.Select(row => ReactionKey.Normalize(row.GetString("Reaction"))));
    }

    public async Task<bool> AreCustomEmojiAsync(IEnumerable<long> documentIds)
    {
        var ids = documentIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return true;
        }

        var attributes = await CustomEmojiAttributeHelper.LoadAsync(database, ids);
        return ids.All(attributes.ContainsKey);
    }
}
