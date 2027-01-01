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

    private static TFeedSettings FromDocument(BsonDocument row) => new()
    {
        ExcludeArchive = row["exclude_archive"].ToBoolean(),
        OpenAdded = row["open_added"].ToBoolean(),
        ExpandedView = row["expanded_view"].ToBoolean(),
        FilterIds = [.. row["filter_ids"].AsBsonArray.Select(x => x.ToInt32())],
        ForYouTranslateToLang = row.GetValue("for_you_translate_to_lang", BsonNull.Value).IsBsonNull
            ? null : row["for_you_translate_to_lang"].AsString,
        ForYouDoNotTranslateLangs = row.GetValue("for_you_do_not_translate_langs", BsonNull.Value).IsBsonNull
            ? null : [.. row["for_you_do_not_translate_langs"].AsBsonArray.Select(x => x.AsString)]
    };
}
