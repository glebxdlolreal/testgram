using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Messenger.Handlers.LatestLayer.Feed;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.ReadModel.Impl;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Tests.Feed;

public sealed class FeedMediaHashTests
{
    [RequiresMongoDbFact]
    public async Task Recommendations_load_only_known_hashes_for_attached_documents_and_live_photos()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var rows = mongo.Database.GetCollection<BsonDocument>("documents");
        await rows.InsertManyAsync([
            new BsonDocument { ["DocumentId"] = 10, ["Sha256"] = "first" },
            new BsonDocument { ["DocumentId"] = 10L, ["Sha256"] = "first" },
            new BsonDocument { ["DocumentId"] = 11L, ["Sha256"] = "video" },
            new BsonDocument { ["DocumentId"] = 12L },
            new BsonDocument { ["DocumentId"] = 13L, ["Sha256"] = "unrelated" }
        ]);

        static IMessageReadModel Post(IMessageMedia media) => Mock.Of<IMessageReadModel>(m => m.Media2 == media);
        static TDocument Document(long id) => new() { Id = id, MimeType = "video/mp4", Attributes = [] };
        var hashes = await GetForYouHandler.LoadMediaHashesAsync(
            mongo.Database.GetCollection<DocumentReadModel>("documents"),
            [
                Post(new TMessageMediaDocument { Document = Document(10) }),
                Post(new TMessageMediaPhoto { Video = Document(11) }),
                Post(new TMessageMediaDocument { Document = Document(12) })
            ]);

        hashes.Count.ShouldBe(2);
        hashes[10].ShouldBe("first");
        hashes[11].ShouldBe("video");
    }
}
