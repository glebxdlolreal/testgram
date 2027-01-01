using MongoDB.Bson;
using Microsoft.Extensions.Options;
using MyTelegram.Messenger.Services.Feed;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.QueryHandlers.MongoDB.Messaging;

namespace MyTelegram.Messenger.Tests.Feed;

public sealed class FeedHiddenChannelsStoreTests
{
    [RequiresMongoDbFact]
    public async Task Exceeding_the_configured_hidden_channel_limit_returns_limit_invalid()
    {
        using var mongo = Stats.EmbeddedMongoServer.Start();
        var store = new FeedHiddenChannelsStore(mongo.Database,
            Microsoft.Extensions.Options.Options.Create(new FeedQueryOptions { HiddenChannelsLimit = 1 }));
        await mongo.Database.GetCollection<BsonDocument>("feed_hidden_channels").InsertOneAsync(new BsonDocument
        {
            ["_id"] = "1001:2001",
            ["user_id"] = 1001L,
            ["channel_id"] = 2001L,
            ["hidden_at"] = 1L
        });

        var error = await Should.ThrowAsync<RpcException>(() => store.SetAsync(1001, 2002, true));

        error.RpcError.Message.ShouldBe("LIMIT_INVALID");
    }
}
