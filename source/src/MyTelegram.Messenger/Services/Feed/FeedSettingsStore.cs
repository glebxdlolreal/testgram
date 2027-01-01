using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Services.Feed;

public interface IFeedSettingsStore
{
    Task<TFeedSettings> GetAsync(long userId, CancellationToken cancellationToken = default);
    Task<TFeedSettings> UpdateAsync(long userId, Action<TFeedSettings> update, CancellationToken cancellationToken = default);
}

internal sealed class FeedSettingsStore(IMongoDatabase database, IQueryProcessor queryProcessor) : IFeedSettingsStore, ITransientDependency
{
    private readonly IMongoCollection<BsonDocument> _settings = database.GetCollection<BsonDocument>("feed_settings");

    public async Task<TFeedSettings> GetAsync(long userId, CancellationToken cancellationToken = default)
    {
        var id = Builders<BsonDocument>.Filter.Eq("_id", userId);
        var row = await _settings.Find(id).FirstOrDefaultAsync(cancellationToken);
        if (row == null)
        {
            var defaults = Fields(new TFeedSettings { FilterIds = [] });
            row = await _settings.FindOneAndUpdateAsync(id, new BsonDocument("$setOnInsert", defaults),
                new FindOneAndUpdateOptions<BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After },
                cancellationToken);
        }

        var settings = FromDocument(row);
        if (settings.FilterIds.Count == 0) return settings;
        var filters = await queryProcessor.ProcessAsync(new GetDialogFiltersQuery(userId), cancellationToken);
        var valid = filters.Select(x => x.Filter.Id).Where(id => id > 0).ToHashSet();
        var stale = settings.FilterIds.Where(id => !valid.Contains(id)).ToArray();
        if (stale.Length == 0) return settings;

        // Only pull deleted folders; another session may have just selected a different list.
        row = await _settings.FindOneAndUpdateAsync(id, Builders<BsonDocument>.Update
                .PullAll("filter_ids", stale).Set("updated_at", DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
            new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After }, cancellationToken);
        return FromDocument(row);
    }

    public async Task<TFeedSettings> UpdateAsync(long userId, Action<TFeedSettings> update,
        CancellationToken cancellationToken = default)
    {
        var settings = await GetAsync(userId, cancellationToken);
        var before = Fields(settings);
        update(settings);
        var changes = Fields(settings);
        foreach (var field in before)
            if (field.Name != "updated_at" && changes[field.Name].Equals(field.Value))
                changes.Remove(field.Name);
        var row = await _settings.FindOneAndUpdateAsync(Builders<BsonDocument>.Filter.Eq("_id", userId),
            new BsonDocument("$set", changes),
            new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After }, cancellationToken);
        return FromDocument(row);
    }

    private static BsonDocument Fields(TFeedSettings settings) => new()
    {
        ["exclude_archive"] = settings.ExcludeArchive,
        ["open_added"] = settings.OpenAdded,
        ["expanded_view"] = settings.ExpandedView,
        ["filter_ids"] = new BsonArray(settings.FilterIds),
        ["for_you_translate_to_lang"] = settings.ForYouTranslateToLang == null
            ? BsonNull.Value : new BsonString(settings.ForYouTranslateToLang),
        ["for_you_do_not_translate_langs"] = settings.ForYouDoNotTranslateLangs == null
            ? BsonNull.Value : new BsonArray(settings.ForYouDoNotTranslateLangs),
        ["updated_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
    };

    internal static TFeedSettings FromDocument(BsonDocument row) => new()
    {
        ExcludeArchive = GetBoolean(row, "exclude_archive"),
        OpenAdded = GetBoolean(row, "open_added"),
        ExpandedView = GetBoolean(row, "expanded_view"),
        FilterIds = GetIntArray(row, "filter_ids"),
        ForYouTranslateToLang = GetString(row, "for_you_translate_to_lang"),
        ForYouDoNotTranslateLangs = GetStringArray(row, "for_you_do_not_translate_langs")
    };

    private static bool GetBoolean(BsonDocument row, string name) =>
        row.TryGetValue(name, out var value) && value.IsBoolean && value.AsBoolean;

    private static TVector<int> GetIntArray(BsonDocument row, string name)
    {
        if (!row.TryGetValue(name, out var value) || !value.IsBsonArray) return [];
        var result = new List<int>(value.AsBsonArray.Count);
        foreach (var item in value.AsBsonArray)
        {
            if (!FeedBsonValues.TryGetInt32(item, out var number)) return [];
            result.Add(number);
        }
        return [.. result];
    }

    private static string? GetString(BsonDocument row, string name) =>
        row.TryGetValue(name, out var value) && value.IsString ? value.AsString : null;

    private static TVector<string>? GetStringArray(BsonDocument row, string name)
    {
        if (!row.TryGetValue(name, out var value) || value.IsBsonNull) return null;
        if (!value.IsBsonArray || value.AsBsonArray.Any(item => !item.IsString)) return null;
        return [.. value.AsBsonArray.Select(item => item.AsString)];
    }
}
