using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Abstractions;
using MyTelegram.Core;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Schema;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Tests.StarGifts;

/// <summary>
/// Regression tests for Star Gift ordering when legacy MongoDB documents omit fields added later
/// (<c>PinnedOrder</c> on <c>saved-star-gifts</c>, <c>SortOrder</c> on <c>star-gifts</c>).
/// Under MongoDB's BSON type comparison order, <c>missing &lt; Int32(0)</c>, so naive ascending sorts
/// placed legacy gifts above newer gifts carrying explicit <c>0</c> (or even negative values).
/// </summary>
public class StarGiftOrderingTests
{
    private const long OwnerUserId = 2010001;

    private static IRequestInput CreateInput(long userId = OwnerUserId) => new RequestInput(
        "conn-1",
        ConnectionType.Generic,
        Guid.NewGuid(),
        0,
        1001,
        2001,
        userId,
        3001,
        4001,
        237,
        DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        DeviceType.Android,
        "127.0.0.1",
        0,
        0);

    private static BsonDocument LegacySavedGiftBson(long randomId, int date, bool pinnedToTop = false) => new()
    {
        { "_id", ObjectId.GenerateNewId() },
        { "OwnerUserId", OwnerUserId },
        { "OwnerChannelId", 0L },
        { "FromUserId", 5L },
        { "MessageId", 0 },
        { "GiftId", 1L },
        { "Stars", 100L },
        { "ConvertStars", 80L },
        { "Saved", true },
        { "Date", date },
        { "RandomId", randomId },
        { "PinnedToTop", pinnedToTop },
        // Deliberately omit PinnedOrder to mirror pre-2026-12-06 MongoDB documents.
    };

    private static SavedStarGiftDocument NewSavedGift(
        long randomId,
        int date,
        bool pinnedToTop = false,
        int pinnedOrder = 0,
        ObjectId? id = null) => new()
    {
        Id = id ?? ObjectId.GenerateNewId(),
        OwnerUserId = OwnerUserId,
        OwnerChannelId = 0,
        FromUserId = 5,
        GiftId = 1,
        Stars = 100,
        ConvertStars = 80,
        Saved = true,
        Date = date,
        RandomId = randomId,
        PinnedToTop = pinnedToTop,
        PinnedOrder = pinnedOrder,
    };

    [RequiresMongoDbFact]
    public async Task Newer_unpinned_gifts_with_zero_PinnedOrder_sort_above_legacy_gifts_missing_PinnedOrder()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var rawCol = mongo.Database.GetCollection<BsonDocument>("saved-star-gifts");
        var typedCol = mongo.Database.GetCollection<SavedStarGiftDocument>("saved-star-gifts");

        await rawCol.InsertManyAsync([
            LegacySavedGiftBson(randomId: 101, date: 1775997612),
            LegacySavedGiftBson(randomId: 102, date: 1780685021),
        ]);
        await typedCol.InsertManyAsync([
            NewSavedGift(randomId: 201, date: 1796885215, pinnedToTop: false, pinnedOrder: 0),
            NewSavedGift(randomId: 202, date: 1796931306, pinnedToTop: false, pinnedOrder: 0),
        ]);

        var filter = Builders<SavedStarGiftDocument>.Filter.Eq(d => d.OwnerUserId, OwnerUserId);
        var ordered = await GetSavedStarGiftsHandler.FindSortedByPinAndDateAsync(typedCol, filter, skip: 0, limit: 10);

        ordered.Select(d => d.RandomId).ShouldBe([202L, 201L, 102L, 101L]);
    }

    [RequiresMongoDbFact]
    public async Task Pinned_gifts_stay_on_top_in_PinnedOrder_and_unpinned_gifts_ignore_stale_PinnedOrder()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var rawCol = mongo.Database.GetCollection<BsonDocument>("saved-star-gifts");
        var typedCol = mongo.Database.GetCollection<SavedStarGiftDocument>("saved-star-gifts");

        await rawCol.InsertManyAsync([
            LegacySavedGiftBson(randomId: 10, date: 1780000000, pinnedToTop: false),
            // Legacy pinned doc without PinnedOrder should coalesce to 0 and stay pinned.
            LegacySavedGiftBson(randomId: 20, date: 1790000000, pinnedToTop: true),
        ]);
        await typedCol.InsertManyAsync([
            // Pinned gifts with dates intentionally opposite to PinnedOrder so PinnedOrder decides.
            NewSavedGift(randomId: 21, date: 1795000000, pinnedToTop: true, pinnedOrder: 2),
            NewSavedGift(randomId: 22, date: 1785000000, pinnedToTop: true, pinnedOrder: 1),
            // Unpinned gift carrying a stale non-zero PinnedOrder must still sort strictly by Date.
            NewSavedGift(randomId: 30, date: 1797000000, pinnedToTop: false, pinnedOrder: 4),
            NewSavedGift(randomId: 31, date: 1796000000, pinnedToTop: false, pinnedOrder: 0),
        ]);

        var filter = Builders<SavedStarGiftDocument>.Filter.Eq(d => d.OwnerUserId, OwnerUserId);
        var ordered = await GetSavedStarGiftsHandler.FindSortedByPinAndDateAsync(typedCol, filter, skip: 0, limit: 20);

        // Pinned: legacy (order=0), order=1, order=2; then unpinned strictly newest-first: 30, 31, 10.
        ordered.Select(d => d.RandomId).ShouldBe([20L, 22L, 21L, 30L, 31L, 10L]);
    }

    [RequiresMongoDbFact]
    public async Task Pagination_over_pin_and_date_sort_is_stable_across_ties()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var rawCol = mongo.Database.GetCollection<BsonDocument>("saved-star-gifts");
        var typedCol = mongo.Database.GetCollection<SavedStarGiftDocument>("saved-star-gifts");

        var idLow = new ObjectId("600000000000000000000001");
        var idHigh = new ObjectId("600000000000000000000002");

        await rawCol.InsertOneAsync(LegacySavedGiftBson(randomId: 1, date: 1700000000));
        await typedCol.InsertManyAsync([
            NewSavedGift(randomId: 2, date: 1800000000, pinnedToTop: false, pinnedOrder: 0, id: idLow),
            NewSavedGift(randomId: 3, date: 1800000000, pinnedToTop: false, pinnedOrder: 0, id: idHigh),
            NewSavedGift(randomId: 4, date: 1750000000, pinnedToTop: true, pinnedOrder: 0),
        ]);

        var filter = Builders<SavedStarGiftDocument>.Filter.Eq(d => d.OwnerUserId, OwnerUserId);
        var page1 = await GetSavedStarGiftsHandler.FindSortedByPinAndDateAsync(typedCol, filter, skip: 0, limit: 2);
        var page2 = await GetSavedStarGiftsHandler.FindSortedByPinAndDateAsync(typedCol, filter, skip: 2, limit: 2);

        page1.Select(d => d.RandomId).ShouldBe([4L, 3L]);
        page2.Select(d => d.RandomId).ShouldBe([2L, 1L]);
    }

    [RequiresMongoDbFact]
    public async Task Unsaving_a_pinned_gift_clears_both_PinnedToTop_and_PinnedOrder()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var typedCol = mongo.Database.GetCollection<SavedStarGiftDocument>("saved-star-gifts");
        var doc = NewSavedGift(randomId: 500, date: 1796939000, pinnedToTop: true, pinnedOrder: 3);
        doc.MessageId = 77;
        await typedCol.InsertOneAsync(doc);

        var access = new Mock<IStarGiftAccessService>();
        access.Setup(a => a.ResolveSavedAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputSavedStarGift>()))
            .ReturnsAsync((doc, new StarGiftOwner(OwnerUserId, 0, true)));
        var messages = new Mock<IStarGiftMessageService>();
        messages.Setup(m => m.UpdateActionAsync(It.IsAny<SavedStarGiftDocument>(), It.IsAny<Func<IMessageAction, IMessageAction?>>()))
            .Returns(Task.CompletedTask);

        var handler = new SaveStarGiftHandler(mongo.Database, access.Object, messages.Object);
        await handler.HandleAsync(CreateInput(), new RequestSaveStarGift
        {
            Stargift = new TInputSavedStarGiftUser { MsgId = 77 },
            Unsave = true,
        });

        var reloaded = await typedCol.Find(d => d.Id == doc.Id).FirstAsync();
        reloaded.Saved.ShouldBeFalse();
        reloaded.PinnedToTop.ShouldBeFalse();
        reloaded.PinnedOrder.ShouldBe(0);
    }

    [RequiresMongoDbFact]
    public async Task Catalogue_sort_treats_missing_SortOrder_as_zero_and_honours_negative_SortOrder()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var rawCol = mongo.Database.GetCollection<BsonDocument>("star-gifts");
        var typedCol = mongo.Database.GetCollection<StarGiftDocument>("star-gifts");

        // Legacy documents without SortOrder (as created by init-star-gifts.sh).
        await rawCol.InsertManyAsync([
            new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() },
                { "GiftId", 1L },
                { "Stars", 100L },
                { "ConvertStars", 80L },
                { "Title", "Legacy Cheap" },
                { "DocumentId", 1001L },
                { "FileReference", new BsonArray() },
                { "DcId", 2 },
            },
            new BsonDocument
            {
                { "_id", ObjectId.GenerateNewId() },
                { "GiftId", 4L },
                { "Stars", 1000L },
                { "ConvertStars", 800L },
                { "Title", "Legacy Expensive" },
                { "DocumentId", 1004L },
                { "FileReference", new BsonArray() },
                { "DcId", 2 },
            },
        ]);

        // Newer documents with explicit SortOrder = 0 and SortOrder = -1.
        await typedCol.InsertManyAsync([
            new StarGiftDocument
            {
                Id = ObjectId.GenerateNewId(),
                GiftId = 5936013938331222567L,
                Stars = 500,
                ConvertStars = 425,
                Title = "Imported Mid",
                SortOrder = 0,
                DocumentId = 2001,
                DcId = 2,
            },
            new StarGiftDocument
            {
                Id = ObjectId.GenerateNewId(),
                GiftId = 999999L,
                Stars = 2000,
                ConvertStars = 1700,
                Title = "Featured Top",
                SortOrder = -1,
                DocumentId = 2002,
                DcId = 2,
            },
        ]);

        var purchases = new Mock<IStarGiftPurchaseService>();
        purchases.Setup(p => p.ExtrasAsync(It.IsAny<long>(), It.IsAny<IReadOnlyCollection<StarGiftDocument>>()))
            .ReturnsAsync((long _, IReadOnlyCollection<StarGiftDocument> gs) =>
                gs.ToDictionary(g => g.GiftId, _ => new StarGiftTlExtras()));
        var users = new Mock<IUserConverterService>();
        var chats = new Mock<IChatConverterService>();

        var handler = new GetStarGiftsHandler(mongo.Database, purchases.Object, users.Object, chats.Object);
        var res = await handler.HandleAsync(CreateInput(), new RequestGetStarGifts { Hash = 0 });
        var result = (res is TRpcResult rpc ? rpc.Result : res).ShouldBeOfType<TStarGifts>();

        result.Gifts.Cast<TStarGift>().Select(g => g.Title)
            .ShouldBe(["Featured Top", "Legacy Cheap", "Imported Mid", "Legacy Expensive"]);
    }
}
