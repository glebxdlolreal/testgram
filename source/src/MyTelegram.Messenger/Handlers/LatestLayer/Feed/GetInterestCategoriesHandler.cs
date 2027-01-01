using MyTelegram.Schema.Feed;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.FeedCatalog;
using MyTelegram.Messenger.Services.Hashing;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Feed;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/feed.getInterestCategories" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ?] [Bot ?] [Anonymous ?]
/// </remarks>
internal sealed class GetInterestCategoriesHandler(IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Feed.RequestGetInterestCategories, MyTelegram.Schema.Feed.IInterestCategories>
{
    protected override async Task<MyTelegram.Schema.Feed.IInterestCategories> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Feed.RequestGetInterestCategories obj)
    {
        var categories = await FeedInterestCatalog.LoadAsync(mongoDatabase);
        var selected = (await ReadSelectedAsync(input.UserId)).Where(id => categories.Any(category => category.Id == id)).ToList();
        var hash = VectorHashHelper.ComputeNonZeroHash(
            categories.Select(category => (long)category.Id)
                .Concat([0L])
                .Concat(selected.Select(id => (long)id)));
        if (obj.Hash != 0 && obj.Hash == hash)
        {
            return new TInterestCategoriesNotModified();
        }

        return new TInterestCategories
        {
            Categories = new TVector<IInterestCategory>(categories.Select(category => category.ToTl())),
            Selected = new TVector<int>(selected)
        };
    }

    internal async Task<List<int>> ReadSelectedAsync(long userId)
    {
        var document = await mongoDatabase.GetCollection<BsonDocument>(SetInterestCategoriesHandler.CollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("_id", userId.ToString()))
            .FirstOrDefaultAsync();
        return document == null || !document.TryGetValue("category_ids", out var ids) || ids is not BsonArray array
            ? []
            : array.Where(value => value.IsInt32).Select(value => value.AsInt32).ToList();
    }
}
