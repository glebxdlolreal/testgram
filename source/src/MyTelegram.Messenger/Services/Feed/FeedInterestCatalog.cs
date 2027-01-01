using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Feed;
using MyTelegram.Schema;
using MyTelegram.Schema.Feed;

namespace MyTelegram.Messenger.Services.FeedCatalog;

internal sealed record FeedInterestCategoryDefinition(int Id, string Title, string Emoji, IReadOnlyList<string> Keywords)
{
    public IInterestCategory ToTl() => new TInterestCategory { Id = Id, Title = Title, Emoji = Emoji };
}

internal static class FeedInterestCatalog
{
    private static readonly IReadOnlyList<FeedInterestCategoryDefinition> Defaults =
    [
        new(1, "AI", "🤖", ["AI"]),
        new(2, "Crypto", "💎", ["Crypto"]),
        new(3, "Biotech", "🧬", ["Biotech"]),
        new(4, "Games", "🕹", ["Games"]),
        new(5, "Sport", "⚽️", ["Sport"]),
        new(6, "Health", "❤️", ["Health"]),
        new(7, "Psychology", "🧠", ["Psychology"]),
        new(8, "Politics", "🏛", ["Politics"]),
        new(9, "Inspiration", "✨", ["Inspiration"])
    ];

    public static HashSet<int> DefaultIds { get; } = Defaults.Select(category => category.Id).ToHashSet();

    public static async Task<IReadOnlyList<FeedInterestCategoryDefinition>> LoadAsync(IMongoDatabase database,
        CancellationToken cancellationToken = default)
    {
        var rows = await database.GetCollection<BsonDocument>("feed_interest_categories")
            .Find(FilterDefinition<BsonDocument>.Empty)
            .ToListAsync(cancellationToken);
        var categories = rows.Select(Read).Where(category => category != null).Cast<FeedInterestCategoryDefinition>()
            .OrderBy(category => category.Id).ToList();
        return categories.Count == 0 ? Defaults : categories;
    }

    private static FeedInterestCategoryDefinition? Read(BsonDocument row)
    {
        var idValue = row.GetValue("id", row.GetValue("Id", row.GetValue("_id", BsonNull.Value)));
        if (!FeedBsonValues.TryGetInt32(idValue, out var id) ||
            !row.TryGetValue("title", out var title) && !row.TryGetValue("Title", out title) ||
            !title.IsString || string.IsNullOrWhiteSpace(title.AsString))
            return null;

        var emojiValue = row.GetValue("emoji", row.GetValue("Emoji", ""));
        var keywordValue = row.GetValue("keywords", row.GetValue("Keywords", BsonNull.Value));
        var keywords = keywordValue is BsonArray values
            ? values.Where(value => value.IsString).Select(value => value.AsString.Trim())
                .Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : [];
        keywords.Add(title.AsString);
        return new FeedInterestCategoryDefinition(id, title.AsString,
            emojiValue.IsString ? emojiValue.AsString : string.Empty, keywords);
    }
}
