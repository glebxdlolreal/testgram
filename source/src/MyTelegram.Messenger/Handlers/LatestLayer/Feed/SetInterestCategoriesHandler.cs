using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.FeedCatalog;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Feed;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/feed.setInterestCategories" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ?] [Bot ?] [Anonymous ?]
/// </remarks>
internal sealed class SetInterestCategoriesHandler(IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Feed.RequestSetInterestCategories, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Feed.RequestSetInterestCategories obj)
    {
        var validCategoryIds = (await FeedInterestCatalog.LoadAsync(mongoDatabase)).Select(category => category.Id).ToHashSet();
        if (obj.CategoryIds == null || obj.CategoryIds.Count > validCategoryIds.Count ||
            obj.CategoryIds.Distinct().Count() != obj.CategoryIds.Count ||
            obj.CategoryIds.Any(id => !validCategoryIds.Contains(id)))
        {
            FeedExtraRpcErrors.InterestCategoryInvalid.ThrowRpcError();
        }

        var categoryIds = obj.CategoryIds.ToList();
        await mongoDatabase.GetCollection<BsonDocument>(CollectionName).ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", input.UserId.ToString()),
            new BsonDocument
            {
                ["_id"] = input.UserId.ToString(),
                ["user_id"] = input.UserId,
                ["category_ids"] = new BsonArray(categoryIds),
                ["updated_at"] = DateTime.UtcNow
            },
            new ReplaceOptions { IsUpsert = true });

        return new TBoolTrue();
    }

    public const string CollectionName = "feed_user_interests";
}
