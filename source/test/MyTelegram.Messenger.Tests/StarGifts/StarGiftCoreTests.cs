using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Converters.Mappers.LatestLayer;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Schema;
using MyTelegram.Schema.Extensions;

namespace MyTelegram.Messenger.Tests.StarGifts;

/// <summary>
/// Feature: Telegram Gifts (https://corefork.telegram.org/api/gifts) — wire shapes and server rules
/// that clients depend on.
/// </summary>
public class StarGiftCoreTests
{
    private static StarGiftDocument Type(Action<StarGiftDocument>? change = null)
    {
        var doc = new StarGiftDocument { GiftId = 7, Stars = 100, ConvertStars = 80, UpgradeStars = 500, Title = "Cake", DocumentId = 11, DcId = 2 };
        change?.Invoke(doc);
        return doc;
    }

    [Fact]
    public void Per_user_limit_without_counts_does_not_claim_the_shared_flag()
    {
        var gift = StarGiftTlBuilder.FromGift(Type(g => { g.LimitedPerUser = true; g.PerUserTotal = 3; }));
        gift.LimitedPerUser.ShouldBeFalse();
        var rt = gift.ToBytes()!.AsMemory().ToTObject<TStarGift>();
        rt.ConvertStars.ShouldBe(80L);
        rt.UpgradeStars.ShouldBe(500L);
    }

    [Fact]
    public void Per_user_remains_comes_from_the_caller_and_round_trips()
    {
        var gift = StarGiftTlBuilder.FromGift(Type(g => { g.LimitedPerUser = true; g.PerUserTotal = 3; }), new StarGiftTlExtras(PerUserRemains: 1));
        var rt = gift.ToBytes()!.AsMemory().ToTObject<TStarGift>();
        rt.LimitedPerUser.ShouldBeTrue();
        rt.PerUserTotal.ShouldBe(3);
        rt.PerUserRemains.ShouldBe(1);
        rt.Title.ShouldBe("Cake");
    }

    [Fact]
    public void Resale_pair_is_written_only_together()
    {
        var gift = StarGiftTlBuilder.FromGift(Type(), new StarGiftTlExtras(ResaleCount: 4));
        gift.AvailabilityResale.ShouldBeNull();
        var full = StarGiftTlBuilder.FromGift(Type(), new StarGiftTlExtras(ResaleCount: 4, ResellMinStars: 125)).ToBytes()!.AsMemory().ToTObject<TStarGift>();
        full.AvailabilityResale.ShouldBe(4L);
        full.ResellMinStars.ShouldBe(125L);
    }

    [Fact]
    public void Incomplete_auction_metadata_drops_the_auction_group()
    {
        var gift = StarGiftTlBuilder.FromGift(Type(g => { g.IsAuction = true; g.AuctionSlug = "cake"; }));
        gift.Auction.ShouldBeFalse();
        gift.ToBytes()!.AsMemory().ToTObject<TStarGift>().UpgradeStars.ShouldBe(500L);
    }

    [Fact]
    public void Upgraded_flag_is_serializable_only_with_its_message_id()
    {
        var action = new TMessageActionStarGift { Gift = StarGiftTlBuilder.FromGift(Type()), Upgraded = true, UpgradeMsgId = 42 };
        action.ToBytes()!.AsMemory().ToTObject<TMessageActionStarGift>().UpgradeMsgId.ShouldBe(42);
    }

    [Fact]
    public void Collectible_carries_craft_chance_and_usd_value()
    {
        var unique = new UniqueStarGiftDocument { UniqueId = 1, GiftId = 7, Title = "Cake", Slug = "Cake-1", Num = 1, OwnerUserId = 5, InitialSaleStars = 1000 };
        var tl = UniqueStarGiftHelper.ToTl(unique);
        tl.CraftChancePermille.ShouldBe(UniqueStarGiftHelper.DefaultCraftChancePermille);
        tl.ValueCurrency.ShouldBe("USD");
        tl.ValueUsdAmount.ShouldBe(1410L);
        tl.ToBytes()!.AsMemory().ToTObject<TStarGiftUnique>().Slug.ShouldBe("Cake-1");
    }

    [Fact]
    public void Bid_levels_are_exact_to_100_then_coarser()
    {
        var positions = AuctionHelper.LevelPositions(2500).ToList();
        positions.Take(100).ShouldBe(Enumerable.Range(1, 100));
        positions.Skip(100).Take(9).ShouldBe([200, 300, 400, 500, 600, 700, 800, 900, 1000]);
        positions.Last().ShouldBe(2000);
    }

    [Fact]
    public void Returned_bid_reports_returned_with_the_bid_fields()
    {
        var auction = new AuctionDocument
        {
            MinBidAmount = 10, GiftsPerRound = 1, TotalRounds = 2, GiftsLeft = 1,
            Bids = [new AuctionBid { UserId = 5, Amount = 20, Date = 100, Returned = true, Outbid = true }]
        };
        var state = AuctionHelper.ToUserState(auction, 5);
        state.Returned.ShouldBeTrue();
        state.BidAmount.ShouldBe(20);
        state.ToBytes()!.AsMemory().ToTObject<TStarGiftAuctionUserState>().BidDate.ShouldBe(100);
    }

    [Fact]
    public void Collection_hash_follows_its_content()
    {
        var doc = new StarGiftCollectionDocument { CollectionId = 1, Title = "a", Items = [new StarGiftCollectionItem { MsgId = 3 }] };
        var before = StarGiftCollectionHelper.ContentHash(doc, null);
        doc.Items.Add(new StarGiftCollectionItem { Slug = "Cake-1" });
        StarGiftCollectionHelper.ContentHash(doc, null).ShouldNotBe(before);
    }

    [Fact]
    public void Only_the_sender_to_another_user_gets_the_prepayment_hash()
    {
        var sender = new Peer(PeerType.User, 9);
        var recipient = new Peer(PeerType.User, 5);
        var action = new TMessageActionStarGift { Gift = StarGiftTlBuilder.FromGift(Type()), CanUpgrade = true, PrepaidUpgradeHash = "abc" };
        var item = new MessageItem(sender, recipient, sender, 9, 77, "", 1, 123, true, MessageAction: action);
        var mapper = new MessageServiceMapper();
        TMessageActionStarGift Render(MessageItem message) => mapper.Map(message).Action.ShouldBeOfType<TMessageActionStarGift>();
        Render(item with { OwnerPeer = recipient, ToPeer = sender, IsOut = false }).PrepaidUpgradeHash.ShouldBeNull();
        Render(item with { ToPeer = sender }).PrepaidUpgradeHash.ShouldBeNull();
        Render(item).PrepaidUpgradeHash.ShouldBe("abc");
    }

    [Fact]
    public void Upgrade_form_tracks_the_gift_even_when_original_details_are_toggled()
    {
        var gift = new TInputSavedStarGiftUser { MsgId = 77 };
        var invoice = new TInputInvoiceStarGiftUpgrade { Stargift = gift };
        var key = StarGiftPaymentForms.Key(invoice);
        invoice.KeepOriginalDetails = true;
        StarGiftPaymentForms.Key(invoice).ShouldBe(key);
        gift.MsgId++;
        StarGiftPaymentForms.Key(invoice).ShouldNotBe(key);
    }

    [RequiresMongoDbFact]
    public async Task Saved_gift_shows_the_sender_to_the_owner_only_when_the_name_is_hidden()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await mongo.Database.GetCollection<StarGiftDocument>("star-gifts").InsertOneAsync(Type());
        var doc = new SavedStarGiftDocument
        {
            Id = ObjectId.GenerateNewId(), OwnerUserId = 5, FromUserId = 9, GiftId = 7, Stars = 100, ConvertStars = 80,
            UpgradeStars = 500, NameHidden = true, Saved = true, Date = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(), MessageText = "hi",
            RandomId = 123, MessageId = 77, PrepaidUpgradeHash = "abc"
        };
        await mongo.Database.GetCollection<SavedStarGiftDocument>("saved-star-gifts").InsertOneAsync(doc);
        var builder = await SavedStarGiftTlBuilder.CreateAsync(mongo.Database, [doc]);

        var mine = await builder.BuildAsync(doc, viewerIsOwner: true);
        mine.FromId.ShouldBeOfType<TPeerUser>().UserId.ShouldBe(9);
        mine.Message.ShouldNotBeNull();
        mine.MsgId.ShouldBe(77);
        mine.CanUpgrade.ShouldBeTrue();
        mine.PrepaidUpgradeHash.ShouldBeNull();
        mine.UpgradeStars.ShouldBeNull();

        var theirs = await builder.BuildAsync(doc, viewerIsOwner: false);
        theirs.PrepaidUpgradeHash.ShouldBe("abc");
        doc.PrepaidUpgrade = true;
        var paid = await builder.BuildAsync(doc, viewerIsOwner: true);
        paid.UpgradeStars.ShouldBe(500L);
        paid.PrepaidUpgradeHash.ShouldBeNull();
        theirs.FromId.ShouldBeNull();
        theirs.Message.ShouldBeNull();
        theirs.ToBytes()!.AsMemory().ToTObject<TSavedStarGift>().NameHidden.ShouldBeTrue();
    }
}
