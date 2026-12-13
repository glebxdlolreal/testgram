using EventFlow.Queries;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Schema;
using MyTelegram.Services.Services;
using Shouldly;

namespace MyTelegram.Messenger.Tests.Bots;

public class BotForumTests
{
    [RequiresMongoDbFact]
    public async Task Owner_updates_only_supplied_flags_and_batched_users_see_them()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        await db.GetCollection<BsonDocument>("botfather-bot-state").InsertOneAsync(new() { { "BotUserId", 88L }, { "OwnerId", 10L } });
        await BotForumSettings.SetAsync(db, 10, 88, true, false, true);
        await BotForumSettings.SetAsync(db, 10, 88, null, true, null);
        await Should.ThrowAsync<RpcException>(() => BotForumSettings.SetAsync(db, 11, 88, false, false, false));
        var bot = new TUser { Id = 88, Bot = true };
        await BotForumSettings.ApplyAsync(db, [bot, new TUser { Id = 10 }]);
        bot.BotForumView.ShouldBeTrue(); bot.BotForumCanManageTopics.ShouldBeTrue(); bot.BotForumSidebar.ShouldBeTrue();
        await BotForumSettings.SetAsync(db, 10, 88, false, null, null);
        BotForumSettings.Apply(db, [bot]);
        bot.BotForumView.ShouldBeFalse(); bot.BotForumCanManageTopics.ShouldBeFalse(); bot.BotForumSidebar.ShouldBeFalse();
    }

    [RequiresMongoDbFact]
    public async Task Topic_lookup_uses_the_account_pair_and_its_own_mailbox_numbering()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        var directory = new BotForumDirectory(db, Mock.Of<IUserAppService>(), Mock.Of<IQueryProcessor>(), Mock.Of<IPeerHelper>(),
            Mock.Of<IAccessHashHelper2>(), Mock.Of<IFromMessagePeerResolver>(), Mock.Of<IBlockCacheAppService>());
        var topics = db.GetCollection<BsonDocument>(BotForumDirectory.CollectionName);
        await topics.InsertManyAsync([new() { { "BotId", 88L }, { "UserId", 10L }, { "BotRoot", 12 }, { "UserRoot", 4 } },
            new() { { "BotId", 88L }, { "UserId", 11L }, { "BotRoot", 13 }, { "UserRoot", 4 } }]);
        var first = new BotForumDialog(88, 10, false, true);
        var second = new BotForumDialog(88, 11, true, true);
        first.Roots(await directory.TopicAsync(first, 4)).ShouldBe(new BotForumRoots(4, 12));
        second.Roots(await directory.TopicAsync(second, 13)).ShouldBe(new BotForumRoots(13, 4));
        (await Should.ThrowAsync<RpcException>(() => directory.TopicAsync(second, 12))).RpcError.Message.ShouldBe("TOPIC_ID_INVALID");
    }
}
