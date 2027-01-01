using MongoDB.Bson;
using MyTelegram.Messenger.Services.Feed;

namespace MyTelegram.Messenger.Tests.Feed;

public sealed class FeedSettingsStoreTests
{
    [Fact]
    public void Older_and_malformed_documents_use_default_settings()
    {
        var oldDocument = new BsonDocument { ["_id"] = 1001L, ["user_id"] = 1001L };
        var malformedDocument = new BsonDocument
        {
            ["_id"] = 1002L,
            ["exclude_archive"] = "true",
            ["open_added"] = BsonNull.Value,
            ["expanded_view"] = 1,
            ["filter_ids"] = "not-an-array",
            ["for_you_translate_to_lang"] = new BsonArray(),
            ["for_you_do_not_translate_langs"] = new BsonArray([new BsonString("en"), new BsonInt32(1)])
        };
        var outOfRangeDocument = new BsonDocument
        {
            ["filter_ids"] = new BsonArray([new BsonInt64(long.MaxValue)])
        };

        var oldSettings = FeedSettingsStore.FromDocument(oldDocument);
        var malformedSettings = FeedSettingsStore.FromDocument(malformedDocument);
        var outOfRangeSettings = FeedSettingsStore.FromDocument(outOfRangeDocument);

        Assert.False(oldSettings.ExcludeArchive);
        Assert.False(oldSettings.OpenAdded);
        Assert.False(oldSettings.ExpandedView);
        Assert.Empty(oldSettings.FilterIds);
        Assert.Null(oldSettings.ForYouTranslateToLang);
        Assert.Null(oldSettings.ForYouDoNotTranslateLangs);
        Assert.False(malformedSettings.ExcludeArchive);
        Assert.False(malformedSettings.OpenAdded);
        Assert.False(malformedSettings.ExpandedView);
        Assert.Empty(malformedSettings.FilterIds);
        Assert.Null(malformedSettings.ForYouTranslateToLang);
        Assert.Null(malformedSettings.ForYouDoNotTranslateLangs);
        Assert.Empty(outOfRangeSettings.FilterIds);
    }
}
