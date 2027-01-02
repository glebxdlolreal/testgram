using MongoDB.Bson;
using MyTelegram.Messenger.Handlers.LatestLayer.Channels;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.QueryHandlers.MongoDB.Channel;

namespace MyTelegram.Messenger.Tests.Feed;

public sealed class GetInNewsChannelIdListQueryHandlerTests
{
    [RequiresMongoDbFact]
    public async Task Returns_only_enabled_channels_for_the_requested_user()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var collection = mongo.Database.GetCollection<BsonDocument>(EditChannelNewsHandler.CollectionName);
        await collection.InsertManyAsync(
        [
            new BsonDocument { ["_id"] = "42:10", ["user_id"] = 42L, ["channel_id"] = 10L, ["in_news"] = true },
            new BsonDocument { ["_id"] = "42:20", ["user_id"] = 42L, ["channel_id"] = 20L, ["in_news"] = false },
            new BsonDocument { ["_id"] = "43:30", ["user_id"] = 43L, ["channel_id"] = 30L, ["in_news"] = true }
        ]);
        var handler = new GetInNewsChannelIdListQueryHandler(mongo.Database);

        var result = await handler.ExecuteQueryAsync(
            new GetInNewsChannelIdListQuery(42, EditChannelNewsHandler.CollectionName), CancellationToken.None);

        Assert.Equal([10L], result);
    }
}
