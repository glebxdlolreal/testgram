using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.EventFlow.MongoDB;
using MyTelegram.EventFlow.MongoDB.ReadStores;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.QueryHandlers.MongoDB.Messaging;
using MyTelegram.ReadModel.MongoDB;

namespace MyTelegram.Messenger.Tests;

public class DeleteHistoryTests
{
    [RequiresMongoDbFact]
    public async Task FullRevokeIncludesUnpairedCopiesAndRespectsScope()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var rows = mongo.Database.GetCollection<BsonDocument>("eventflow-messagereadmodel");
        await rows.InsertManyAsync([Row(1, 2, 10), Row(2, 1, 50), Row(2, 1, 51),
            Row(2, 3, 52), Row(1, 3, 11), Row(2, 1, 53, true)]);
        var handler = new GetMessageItemListToBeDeletedQuery2Handler(new MongoDbQueryOnlyReadModelStore<MessageReadModel>(
            new QueryOnlyReadModelDescriptionProvider(), new MongoDbContext(mongo.Database),
            NullLogger<MongoDbQueryOnlyReadModelStore<MessageReadModel, IMongoDbContext>>.Instance));
        var query = new GetMessageItemListToBeDeletedQuery2(1, 2, int.MaxValue, 500, true, PeerType.User);
        async Task<int[]> SelectIds(GetMessageItemListToBeDeletedQuery2 request) =>
            (await handler.ExecuteQueryAsync(request, default)).Select(x => x.MessageId).Order().ToArray();

        (await SelectIds(query)).ShouldBe([10, 50, 51]);
        (await SelectIds(query with { Revoke = false })).ShouldBe([10]);
        (await SelectIds(query with { MaxId = 0, MinDate = 50, MaxDate = 50 })).ShouldBe([50]);
        (await SelectIds(query with { Limit = 1 })).Length.ShouldBe(2);
        (await SelectIds(query with { Revoke = false, MaxId = 10 })).ShouldBe([10]);
        (await SelectIds(query with { Revoke = false, MaxId = 9 })).ShouldBeEmpty();
    }

    private static BsonDocument Row(long owner, long peer, int id, bool quickReply = false) => new()
    {
        { "OwnerPeerId", owner }, { "ToPeerId", peer }, { "ToPeerType", (int)PeerType.User },
        { "MessageId", id }, { "Date", id }, { "IsQuickReplyMessage", quickReply }
    };
}
