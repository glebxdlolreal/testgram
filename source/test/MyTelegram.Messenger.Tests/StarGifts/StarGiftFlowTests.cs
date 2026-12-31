using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Moq;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.Themes;
using MyTelegram.Messenger.Services.TwoFactor;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Extensions;
using MyTelegram.Schema.Payments;
using MyTelegram.Services.Extensions;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.StarGifts;

public class StarGiftFlowTests
{
    private const long Owner = 2010010, Buyer = 2010020;
    private readonly IRequestInput input = Mock.Of<IRequestInput>(i => i.UserId == Owner);
    private static IMongoCollection<UniqueStarGiftDocument> Uniques(IMongoDatabase db) => db.GetCollection<UniqueStarGiftDocument>("unique-star-gifts");
    private static IMongoCollection<SavedStarGiftDocument> Saved(IMongoDatabase db) => db.GetCollection<SavedStarGiftDocument>("saved-star-gifts");
    private static TInputSavedStarGiftUser Ref(int id) => new() { MsgId = id };
    private static UniqueStarGiftDocument Gift(int id, long type = 7) => new()
    {
        GiftId = type, Num = id, UniqueId = id, OwnerUserId = Owner, Title = "Lake", Slug = $"Lake-{id}",
        Date = 100, ResellStars = 150 + id, TransferStars = 20,
        Attributes = [new() { Type = "model", DocumentId = 11 }, new() { Type = "pattern", Name = "Bird", DocumentId = 13 },
            new() { Type = "backdrop", BackdropId = 17 }]
    };

    private static async Task Seed(IMongoDatabase db, params UniqueStarGiftDocument[] gifts)
    {
        await db.GetCollection<StarGiftDocument>("star-gifts").InsertManyAsync(gifts.Select(d => d.GiftId).Distinct()
            .Select(id => new StarGiftDocument { GiftId = id, DocumentId = id, Title = "Lake", Stars = 100, AvailabilityTotal = 50 }));
        await Uniques(db).InsertManyAsync(gifts);
        await Saved(db).InsertManyAsync(gifts.Select(d => new SavedStarGiftDocument
        {
            OwnerUserId = Owner, GiftId = d.GiftId, IsUnique = true, UniqueSlug = d.Slug, MessageId = d.Num, Saved = true
        }));
    }

    private static IUserConverterService Users()
    {
        var users = new Mock<IUserConverterService>();
        users.Setup(u => u.GetUserListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(), true, false)).ReturnsAsync([]);
        return users.Object;
    }

    private static StarGiftCollectibleService Service(IMongoDatabase db)
    {
        var queries = new Mock<IQueryProcessor>();
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetUserByIdQuery>(), It.IsAny<CancellationToken>())).ReturnsAsync(Mock.Of<IUserReadModel>());
        var peers = new Mock<IPeerHelper>();
        peers.Setup(p => p.GetPeer(It.IsAny<IInputPeer>(), It.IsAny<long>())).Returns(new Peer(PeerType.User, Buyer));
        return new(db, peers.Object, queries.Object, Mock.Of<IPrivacyAppService>(), Mock.Of<IMessageAppService>(),
            Mock.Of<IObjectMessageSender>(), new StarGiftAccessService(db, queries.Object), Mock.Of<IStarGiftMessageService>(),
            Mock.Of<IChatThemeService>(), NullLogger<StarGiftCollectibleService>.Instance);
    }

    [RequiresMongoDbFact]
    public async Task Both_checkout_handlers_consume_the_same_form_once()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        await db.GetCollection<StarGiftDocument>("star-gifts").InsertOneAsync(new() { GiftId = 7, Stars = 100, DocumentId = 11 });
        await StarsBalanceHelper.AddBalanceAsync(db, Owner, 30000);
        var invoice = new TInputInvoiceStarGift { GiftId = 7, Peer = new TInputPeerSelf() };
        var id = await StarGiftPaymentForms.IssueAsync(db, Owner, invoice, 100);
        var peers = new Mock<IPeerHelper>();
        peers.Setup(p => p.GetPeer(invoice.Peer, Owner)).Returns(new Peer(PeerType.Self, Owner));
        var sender = Mock.Of<IObjectMessageSender>();
        var purchase = new StarGiftPurchaseService(db, peers.Object, Mock.Of<IQueryProcessor>(), Mock.Of<IPrivacyAppService>(),
            Mock.Of<IMessageAppService>(), sender, NullLogger<StarGiftPurchaseService>.Instance);
        var stars = new SendStarsFormHandler(db, null!, null!, null!, sender, null!, null!, null!, null!, null!, null!, null!,
            null!, null!, purchase, null!, null!, null!);
        var card = new SendPaymentFormHandler(db, null!, null!, null!, null!, sender, null!, null!, null!, null!, null!, null!,
            null!, null!, null!, null!, purchase, null!, null!, null!, null!, null!, null!, null!);
        await stars.HandleAsync(input, new RequestSendStarsForm { Invoice = invoice, FormId = id });
        var error = await Should.ThrowAsync<RpcException>(() => card.HandleAsync(input, new RequestSendPaymentForm { Invoice = invoice, FormId = id }));
        error.RpcError.Message.ShouldBe("FORM_SUBMIT_DUPLICATE");
        (await StarsBalanceHelper.GetBalanceAsync(db, Owner)).ShouldBe(29900);
        (await Saved(db).CountDocumentsAsync(d => d.OwnerUserId == Owner)).ShouldBe(1);
    }

    [RequiresMongoDbFact]
    public async Task Catalogue_includes_TON_only_and_mixed_collections_without_double_counting()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        var ton = Gift(1);
        ton.ResellStars = 0;
        ton.ResaleTonOnly = true;
        ton.ResellTon = 1_000_000_000;
        var both = Gift(2, 8);
        both.ResellTon = 2_000_000_000;
        var legacy = Gift(3, 8);
        legacy.ResellStars = 0;
        legacy.ResellTon = 1_000_000_000;
        var burned = Gift(4);
        burned.Burned = true;
        await Seed(db, ton, both, legacy, burned);
        var purchases = new StarGiftPurchaseService(db, null!, null!, null!, null!, null!, null!);
        var extras = await purchases.ExtrasAsync(Owner, [new() { GiftId = 7 }, new() { GiftId = 8 }]);
        var listing = UniqueStarGiftHelper.ToTl(legacy).ToBytes()!.AsMemory().ToTObject<TStarGiftUnique>();
        listing.ResaleTonOnly.ShouldBeTrue();
        listing.ResellAmount![0].ShouldBeOfType<TStarsAmount>().Amount.ShouldBe(251L);
        listing.ResellAmount[1].ShouldBeOfType<TStarsTonAmount>().Amount.ShouldBe(legacy.ResellTon);
        extras[7].ResaleCount.ShouldBe(1L);
        extras[7].ResellMinStars.ShouldBe(251L);
        extras[8].ResaleCount.ShouldBe(2L);
        extras[8].ResellMinStars.ShouldBe(152L);
    }

    [RequiresMongoDbFact]
    public async Task Walletless_market_honors_currency_filters_in_both_search_modes()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        var ton = Gift(1);
        ton.ResellStars = 0;
        ton.ResellTon = 1_000_000_000;
        ton.ResaleTonOnly = true;
        await Seed(db, ton, Gift(2));
        var config = new Mock<IAppConfigHelper>();
        config.Setup(c => c.GetAppConfig()).Returns(new TJsonObject { Value = [
            new TJsonObjectValue { Key = "wallet_available", Value = new TJsonBool { Value = false } },
            new TJsonObjectValue { Key = "stargifts_ton_resale", Value = new TJsonString { Value = "default" } }
        ] });
        var service = new StarGiftResaleService(db, Users(), Mock.Of<IChatConverterService>(), config.Object);
        foreach (var merged in new[] { false, true })
        {
            async Task Check(bool stars, bool ton, params int[] expected)
            {
                var request = new RequestGetResaleStarGiftsMerged
                {
                    GiftIds = [7], Query = merged ? "Bird" : null, StarsOnly = stars, TonOnly = ton,
                    SortByNum = true, Offset = "", Limit = 15
                };
                var page = (TResaleStarGifts)await service.SearchAsync(input, request, merged: merged);
                page.Count.ShouldBe(expected.Length);
                page.Gifts.Cast<TStarGiftUnique>().Select(g => g.Num).ShouldBe(expected);
            }

            await Check(true, false, 2);
            await Check(false, true, 1);
            await Check(true, true, 1, 2);
            await Check(false, false, 1, 2);
        }
    }

    [RequiresMongoDbFact]
    public async Task Merged_search_paginates_filtered_results_and_reuses_the_attribute_hash()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        var ton = Gift(3);
        ton.ResaleTonOnly = true;
        ton.ResellTon = 2000000000;
        var burned = Gift(4);
        burned.Burned = true;
        await Seed(db, Gift(1), Gift(2, 8), ton, burned);
        var service = new StarGiftResaleService(db, Users(), Mock.Of<IChatConverterService>(), Mock.Of<IAppConfigHelper>());
        var request = new RequestGetResaleStarGiftsMerged
        {
            GiftIds = [7, 8, 7], Query = "biRD", SortByPrice = true, SortDesc = true, StarsOnly = true,
            Limit = 1, Offset = "", AttributesHash = 0, Attributes = [new TStarGiftAttributeIdModel { DocumentId = 999 },
                new TStarGiftAttributeIdPattern { DocumentId = 13 }, new TStarGiftAttributeIdBackdrop { BackdropId = 17 }]
        };
        async Task<TResaleStarGifts> Search() => (await service.SearchAsync(input, request)).ToBytes()!.AsMemory().ToTObject<TResaleStarGifts>();
        var first = await Search();
        first.Count.ShouldBe(2);
        first.Gifts.Single().ShouldBeOfType<TStarGiftUnique>().Num.ShouldBe(2);
        first.Counters!.Count.ShouldBe(3);
        first.AttributesHash.ShouldNotBeNull().ShouldNotBe(0);
        request.AttributesHash = first.AttributesHash;
        (await Search()).Attributes.ShouldBeNull();
        request.Offset = first.NextOffset!;
        var next = await Search();
        next.NextOffset.ShouldBeNull();
        next.Counters.ShouldBeNull();
        next.Gifts.Single().ShouldBeOfType<TStarGiftUnique>().Num.ShouldBe(1);
        request.Offset = "";
        request.StarsOnly = false;
        request.TonOnly = true;
        (await Search()).Gifts.Single().ShouldBeOfType<TStarGiftUnique>().Num.ShouldBe(3);
        request.GiftIds = [7];
        (await Search()).Count.ShouldBe(0);
        request.GiftIds = [];
        await Should.ThrowAsync<RpcException>(Search);
    }

    [RequiresMongoDbFact]
    public async Task Craft_only_models_and_inheritance_match_the_preview_and_burn_once()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        await Seed(db, Gift(1), Gift(2), Gift(3), Gift(4));
        var service = Service(db);
        IInputSavedStarGift[] refs = [Ref(1), Ref(2), Ref(3), Ref(4)];
        await Should.ThrowAsync<RpcException>(() => service.CraftAsync(input, refs));
        (await Uniques(db).CountDocumentsAsync(d => d.Burned)).ShouldBe(0);
        await db.GetCollection<UpgradeConfigEntry>("star-gift-upgrade-config").InsertManyAsync([
            new() { GiftId = 7, Type = "model", DocumentId = 888, Crafted = true, RarityPermille = 1000 },
            new() { GiftId = 7, Type = "pattern", DocumentId = 999, RarityPermille = 1000 },
            new() { GiftId = 7, Type = "backdrop", BackdropId = 222, RarityPermille = 1000 }]);
        var type = await db.GetCollection<StarGiftDocument>("star-gifts").Find(_ => true).SingleAsync();
        (await UpgradeAttributeHelper.GetAllAsync(db, type)).OfType<TStarGiftAttributeModel>().Single(a => a.Crafted)
            .Document.ShouldBeOfType<TDocument>().Id.ShouldBe(888);
        await Should.ThrowAsync<RpcException>(() => service.CraftAsync(input, [Ref(1), Ref(1)]));
        await service.CraftAsync(input, refs);
        var crafted = await Uniques(db).Find(d => !d.Burned).SingleAsync();
        crafted.Crafted.ShouldBeTrue();
        crafted.UniqueId.ShouldBe(1);
        crafted.ResellStars.ShouldBe(0);
        crafted.Attributes.Single(a => a.Type == "model").DocumentId.ShouldBe(888);
        crafted.Attributes.Single(a => a.Type == "pattern").DocumentId.ShouldBe(13);
        crafted.Attributes.Single(a => a.Type == "backdrop").BackdropId.ShouldBe(17);
        (await Saved(db).CountDocumentsAsync(_ => true)).ShouldBe(1);

        var lookup = new GetUniqueStarGiftHandler(db, Users(), Mock.Of<IChatConverterService>());
        var result = (TRpcResult)await lookup.HandleAsync(input, new RequestGetUniqueStarGift { Slug = "Lake-1" });
        result.Result.ShouldBeOfType<TUniqueStarGift>().Gift.ShouldBeOfType<TStarGiftUnique>().Crafted.ShouldBeTrue();
        var burned = await Should.ThrowAsync<RpcException>(() =>
            lookup.HandleAsync(input, new RequestGetUniqueStarGift { Slug = "Lake-2" }));
        burned.RpcError.ShouldBe(new RpcError(400, "STARGIFT_ALREADY_BURNED"));

        await Should.ThrowAsync<RpcException>(() => service.CraftAsync(input, refs));
    }

    [RequiresMongoDbFact]
    public async Task History_and_profile_follow_current_craft_models_and_ownership()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        var gift = Gift(1);
        await Seed(db, gift);
        var doc = await Saved(db).Find(_ => true).SingleAsync();
        var original = new TMessageActionStarGiftUnique { Gift = UniqueStarGiftHelper.ToTl(gift), CanCraftAt = 1, TransferStars = 20 };
        var message = new TMessageService { Action = original };
        async Task Check(int? expected)
        {
            var builder = await SavedStarGiftTlBuilder.CreateAsync(db, [doc]);
            var profile = await builder.BuildAsync(doc, true);
            await GiftMessageCraftAvailability.ApplyAsync(db, [message]);
            var action = message.Action.ShouldBeOfType<TMessageActionStarGiftUnique>();
            action.CanCraftAt.ShouldBe(expected);
            action.CanCraftAt.ShouldBe(profile.CanCraftAt);
            action.Gift.ShouldBeOfType<TStarGiftUnique>().CraftChancePermille.ShouldBe(
                profile.Gift.ShouldBeOfType<TStarGiftUnique>().CraftChancePermille);
            action.TransferStars.ShouldBe(20);
        }
        await Check(null);
        await db.GetCollection<CraftAttributeConfigEntry>("star-gift-craft-config").InsertOneAsync(new()
            { Type = "model", GiftId = 7, DocumentId = 654, RarityPermille = 1000 });
        await Check(100);
        await Uniques(db).UpdateOneAsync(g => g.UniqueId == 1, Builders<UniqueStarGiftDocument>.Update.Set(g => g.OwnerUserId, Buyer));
        await GiftMessageCraftAvailability.ApplyAsync(db, [message]);
        message.Action.ShouldBeOfType<TMessageActionStarGiftUnique>().CanCraftAt.ShouldBeNull();
        original.CanCraftAt.ShouldBe(1);
        new TMessageActionStarGiftUnique { Gift = original.Gift }.WithoutCooldowns().CanCraftAt.ShouldBeNull();
    }

    [RequiresMongoDbFact]
    public async Task Craft_list_and_history_expose_immediate_availability_only_for_eligible_gifts()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        var disabled = Gift(2);
        disabled.CraftChancePermille = 0;
        var moved = Gift(3);
        moved.OwnerUserId = Buyer;
        var used = Gift(4);
        used.Crafted = true;
        await Seed(db, Gift(1), disabled, moved, used);
        var handler = new GetCraftStarGiftsHandler(db, Users(), Mock.Of<IChatConverterService>());
        var unavailable = (TRpcResult)await handler.HandleAsync(input, new RequestGetCraftStarGifts { GiftId = 7, Offset = "", Limit = 1 });
        unavailable.Result.ShouldBeOfType<TSavedStarGifts>().Count.ShouldBe(0);
        await db.GetCollection<CraftAttributeConfigEntry>("star-gift-craft-config").InsertOneAsync(new()
            { Type = "model", GiftId = 7, DocumentId = 654, RarityPermille = 1000 });
        var result = (TRpcResult)await handler.HandleAsync(input, new RequestGetCraftStarGifts { GiftId = 7, Offset = "", Limit = 1 });
        var list = result.Result.ShouldBeOfType<TSavedStarGifts>();
        list.Count.ShouldBe(1);
        var saved = list.Gifts.Single().ShouldBeOfType<TSavedStarGift>();
        saved.CanCraftAt.ShouldBe(100);
        saved.TransferStars.ShouldBe(20);
        new TMessageActionStarGiftUnique { Gift = saved.Gift, CanCraftAt = int.MaxValue }.WithoutCooldowns().CanCraftAt.ShouldBe(1);
        await Should.ThrowAsync<RpcException>(() => Service(db).CraftAsync(input, [Ref(2)]));
    }

    [RequiresMongoDbFact]
    public async Task Incident_hold_blocks_movement_and_craft_without_charging_or_consuming_inputs()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        var held = Gift(1);
        held.IncidentHoldUntil = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 600;
        await Seed(db, held, Gift(2));
        await StarsBalanceHelper.AddBalanceAsync(db, Owner, 100);
        var service = Service(db);
        var to = new TInputPeerUser { UserId = Buyer };
        var error = await Should.ThrowAsync<RpcException>(() => service.TransferAsync(input, Ref(1), to, true, 20));
        error.RpcError.Message.ShouldStartWith("STARGIFT_TRANSFER_TOO_EARLY_");
        await Should.ThrowAsync<RpcException>(() => service.ResalePriceAsync(input, held.Slug, false));
        await Should.ThrowAsync<RpcException>(() => service.CraftAsync(input, [Ref(2), Ref(1)]));
        var stale = Gift(1);
        stale.Id = held.Id;
        await Should.ThrowAsync<RpcException>(() => service.MoveToBuyerAsync(stale, Buyer, 200));
        (await Uniques(db).CountDocumentsAsync(d => d.OwnerUserId == Owner && !d.Burned)).ShouldBe(2);
        (await StarsBalanceHelper.GetBalanceAsync(db, Owner)).ShouldBe(100);
        await Uniques(db).UpdateOneAsync(d => d.Slug == held.Slug,
            Builders<UniqueStarGiftDocument>.Update.Set(d => d.IncidentHoldUntil, 1L));
        await service.TransferAsync(input, Ref(1), to, true, 20);
        (await StarsBalanceHelper.GetBalanceAsync(db, Owner)).ShouldBe(80);
        (await Uniques(db).Find(d => d.Slug == held.Slug).SingleAsync()).OwnerUserId.ShouldBe(Buyer);
    }

    [RequiresMongoDbFact]
    public async Task Paid_transfer_needs_a_form_and_only_debits_the_sender_once()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        await Seed(db, Gift(1));
        await StarsBalanceHelper.AddBalanceAsync(db, Owner, 100);
        var service = Service(db);
        var invoice = new TInputInvoiceStarGiftTransfer { Stargift = Ref(1), ToId = new TInputPeerUser { UserId = Buyer } };
        var failure = await Should.ThrowAsync<RpcException>(() => service.TransferAsync(input, invoice.Stargift, invoice.ToId, false));
        failure.RpcError.Message.ShouldBe("PAYMENT_REQUIRED");
        var checkout = new StarGiftCheckout(db, null!, service, null!);
        var id = await StarGiftPaymentForms.IssueAsync(db, Owner, invoice, 20);
        await checkout.PayAsync(input, id, invoice);
        (await StarsBalanceHelper.GetBalanceAsync(db, Owner)).ShouldBe(80);
        (await Uniques(db).Find(_ => true).SingleAsync()).OwnerUserId.ShouldBe(Buyer);
        (await Saved(db).Find(_ => true).SingleAsync()).OwnerUserId.ShouldBe(Buyer);
    }

    [Fact]
    public void Auction_form_key_includes_the_gift_amount_and_recipient()
    {
        var bid = new TInputInvoiceStarGiftAuctionBid { GiftId = 8, BidAmount = 200, Peer = new TInputPeerSelf() };
        var key = StarGiftPaymentForms.Key(bid);
        bid.BidAmount++;
        StarGiftPaymentForms.Key(bid).ShouldNotBe(key);
        bid.BidAmount--;
        bid.GiftId++;
        StarGiftPaymentForms.Key(bid).ShouldNotBe(key);
        bid.GiftId--;
        bid.Peer = new TInputPeerUser { UserId = Buyer };
        StarGiftPaymentForms.Key(bid).ShouldNotBe(key);
    }

    [Fact]
    public async Task AcceptStarGiftOnchainOffer_returns_an_RPC_error()
    {
        var error = await Should.ThrowAsync<RpcException>(() => new AcceptStarGiftOnchainOfferHandler().HandleAsync(input, new RequestAcceptStarGiftOnchainOffer()));
        error.RpcError.Message.ShouldBe("UNSUPPORTED");
    }

    [Fact]
    public async Task BuyStarGiftOnchain_returns_an_RPC_error()
    {
        var error = await Should.ThrowAsync<RpcException>(() => new BuyStarGiftOnchainHandler().HandleAsync(input, new RequestBuyStarGiftOnchain()));
        error.RpcError.Message.ShouldBe("UNSUPPORTED");
    }

    [Fact]
    public async Task CancelStarGiftOnchainOffer_returns_an_RPC_error()
    {
        var error = await Should.ThrowAsync<RpcException>(() => new CancelStarGiftOnchainOfferHandler().HandleAsync(input, new RequestCancelStarGiftOnchainOffer()));
        error.RpcError.Message.ShouldBe("UNSUPPORTED");
    }

    [Fact]
    public async Task CancelStarGiftOnchainSale_returns_an_RPC_error()
    {
        var error = await Should.ThrowAsync<RpcException>(() => new CancelStarGiftOnchainSaleHandler().HandleAsync(input, new RequestCancelStarGiftOnchainSale()));
        error.RpcError.Message.ShouldBe("UNSUPPORTED");
    }

    [Fact]
    public async Task DeclineStarGiftOnchainOffer_returns_an_RPC_error()
    {
        var error = await Should.ThrowAsync<RpcException>(() => new DeclineStarGiftOnchainOfferHandler().HandleAsync(input, new RequestDeclineStarGiftOnchainOffer()));
        error.RpcError.Message.ShouldBe("UNSUPPORTED");
    }

    [Fact]
    public async Task DepositStarGift_rejects_empty_slug()
    {
        var error = await Should.ThrowAsync<RpcException>(() => new DepositStarGiftHandler(Mock.Of<IGiftChainService>()).HandleAsync(input, new RequestDepositStarGift()));
        error.RpcError.Message.ShouldBe("STARGIFT_NOT_FOUND");
    }

    [Fact]
    public async Task DisplayStarGift_rejects_empty_slug()
    {
        var error = await Should.ThrowAsync<RpcException>(() => new DisplayStarGiftHandler(Mock.Of<IGiftChainService>()).HandleAsync(input, new RequestDisplayStarGift()));
        error.RpcError.Message.ShouldBe("STARGIFT_NOT_FOUND");
    }

    [Fact]
    public async Task SendStarGiftOnchainOffer_returns_an_RPC_error()
    {
        var error = await Should.ThrowAsync<RpcException>(() => new SendStarGiftOnchainOfferHandler().HandleAsync(input, new RequestSendStarGiftOnchainOffer()));
        error.RpcError.Message.ShouldBe("UNSUPPORTED");
    }

    [Fact]
    public async Task UpdateStarGiftOnchainPrice_returns_an_RPC_error()
    {
        var error = await Should.ThrowAsync<RpcException>(() => new UpdateStarGiftOnchainPriceHandler().HandleAsync(input, new RequestUpdateStarGiftOnchainPrice()));
        error.RpcError.Message.ShouldBe("UNSUPPORTED");
    }
    [RequiresMongoDbFact]
    public async Task Reserved_withdrawal_survives_restart_and_only_one_worker_settles_it()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var gift = Gift(40, 1);
        gift.OriginalRecipientUserId = Buyer;
        gift.FromUserId = Owner;
        gift.NameHidden = true;
        gift.MessageText = "🎁 Спасибо";
        gift.ResellStars = 0;
        gift.NftJob = new GiftChainJob { Kind = "withdraw", Wallet = "test-wallet", Caller = Owner };
        await Seed(mongo.Database, gift);
        var issuer = new Mock<IGiftIssuer>();
        object? withdrawalBody = null;
        issuer.Setup(x => x.Call("withdraw", It.IsAny<object>())).ReturnsAsync(
            System.Text.Json.JsonSerializer.SerializeToElement(new { item = "item-address", chain = new { tx = "tx", owner = "test-wallet" } }))
            .Callback<string, object>((_, body) => withdrawalBody = body);
        var themes = new Mock<MyTelegram.Messenger.Services.Themes.IChatThemeService>();
        themes.Setup(t => t.ClearGiftThemeForGiftAsync(gift.Slug)).Returns(Task.CompletedTask);
        var queries = new Mock<IQueryProcessor>(MockBehavior.Strict);
        queries.Setup(q => q.ProcessAsync(It.Is<GetUsersByUserIdListQuery>(x =>
                x.UserIdList.Count == 1 && x.UserIdList[0] == Buyer), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Mock.Of<IUserReadModel>(u => u.UserId == Buyer && u.FirstName == "星")]);
        GiftChainService Worker() => new(mongo.Database, null!, issuer.Object, queries.Object, null!, themes.Object, null!);
        var blocked = await Should.ThrowAsync<RpcException>(() => Service(mongo.Database).DropOriginalDetailsAsync(input, Ref(40)));
        blocked.RpcError.Message.ShouldBe("STARGIFT_INVALID");
        var claimed = await Task.WhenAll(Worker().ProcessNext(), Worker().ProcessNext());
        claimed.Count(x => x).ShouldBe(1);
        (await Worker().ProcessNext()).ShouldBeFalse();
        var settled = await Uniques(mongo.Database).Find(_ => true).SingleAsync();
        settled.NftJob.ShouldBeNull();
        settled.NftAddress.ShouldBe("item-address");
        settled.NftTransaction.ShouldBe("tx");
        settled.OwnerUserId.ShouldBe(0);
        (await Saved(mongo.Database).CountDocumentsAsync(_ => true)).ShouldBe(0);
        issuer.Verify(x => x.Call("withdraw", It.IsAny<object>()), Times.Once);
        var body = System.Text.Json.JsonSerializer.SerializeToElement(withdrawalBody,
            System.Text.Json.JsonSerializerOptions.Web);
        var details = body.GetProperty("provenance");
        details.GetProperty("senderName").GetString().ShouldBeNull();
        details.GetProperty("senderTelegramId").GetInt64().ShouldBe(0);
        details.GetProperty("recipientName").GetString().ShouldBe("星");
        details.GetProperty("recipientTelegramId").GetInt64().ShouldBe(Buyer);
        details.GetProperty("messageText").GetString().ShouldBe(gift.MessageText);
        details.GetProperty("date").GetInt32().ShouldBe(gift.Date);
    }

    [RequiresMongoDbFact]
    public async Task Withdrawal_requires_ownership_two_factor_and_a_mature_session()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await Seed(mongo.Database, Gift(1));
        var security = new Mock<ITwoFactorService>();
        var freshness = new Mock<MyTelegram.Messenger.Services.Auth.ISessionFreshnessChecker>();
        freshness.Setup(f => f.EnsureMatureAsync(It.IsAny<IRequestInput>(), It.IsAny<CancellationToken>()))
            .Returns(Task.FromException(new RpcException(new RpcError(400, "SESSION_TOO_FRESH_60"))));
        var chain = new Mock<IGiftChainService>();
        var handler = new WithdrawStarGiftHandler(new StarGiftAccessService(mongo.Database, null!), security.Object,
            freshness.Object, chain.Object);
        var request = new RequestWithdrawStarGift { Stargift = Ref(1), TmpPassword = new byte[] { 1 } };
        var missing = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(input, request));
        missing.RpcError.Message.ShouldBe("PASSWORD_MISSING");
        security.Setup(s => s.GetPasswordAsync(Owner)).ReturnsAsync(new UserPasswordDocument());
        var invalid = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(input, request));
        invalid.RpcError.Message.ShouldBe("PASSWORD_HASH_INVALID");
        security.Setup(s => s.ValidateTmpPasswordAsync(Owner, request.TmpPassword)).ReturnsAsync(true);
        var unavailable = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(input, request));
        unavailable.RpcError.Message.ShouldBe("SESSION_TOO_FRESH_60");
        chain.Verify(x => x.Withdraw(It.IsAny<IRequestInput>(), It.IsAny<SavedStarGiftDocument>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
        (await Uniques(mongo.Database).Find(_ => true).SingleAsync()).OwnerUserId.ShouldBe(Owner);
    }

    [RequiresMongoDbFact]
    public async Task Collections_reorder_edit_and_delete_without_losing_gifts()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        await Seed(db, Gift(1), Gift(2));
        var service = new StarGiftCollectionService(db, new StarGiftAccessService(db, null!));
        var peer = new TInputPeerSelf();
        var a = (TStarGiftCollection)await service.CreateAsync(input, peer, "First", [Ref(1), Ref(1)]);
        var b = (TStarGiftCollection)await service.CreateAsync(input, peer, "Second", [Ref(2)]);
        a.GiftsCount.ShouldBe(1);
        await service.ReorderAsync(input, peer, [b.CollectionId, a.CollectionId]);
        var owner = new StarGiftOwner(Owner, 0, true);
        (await service.ListAsync(owner)).First().ShouldBeOfType<TStarGiftCollection>().Title.ShouldBe("Second");
        var changed = (TStarGiftCollection)await service.UpdateAsync(input, peer, a.CollectionId, "Edited", null, [Ref(2)], [Ref(2), Ref(1)]);
        changed.GiftsCount.ShouldBe(2);
        changed.Hash.ShouldNotBe(a.Hash);
        await service.DeleteAsync(input, peer, b.CollectionId);
        (await service.ListAsync(owner)).Count.ShouldBe(1);
        (await Saved(db).CountDocumentsAsync(_ => true)).ShouldBe(2);
    }

    [RequiresMongoDbFact]
    public async Task Resale_rejects_negative_and_fractional_prices_then_pays_seller_once()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        await Seed(db, Gift(1));
        var price = new UpdateStarGiftPriceHandler(db, new StarGiftAccessService(db, null!));
        Task Set(long amount, int nanos = 0) => price.HandleAsync(input, new RequestUpdateStarGiftPrice
        {
            Stargift = Ref(1), ResellAmount = new TStarsAmount { Amount = amount, Nanos = nanos }
        });
        await Should.ThrowAsync<RpcException>(() => Set(-1));
        await Should.ThrowAsync<RpcException>(() => Set(0, 10));
        (await Uniques(db).Find(_ => true).SingleAsync()).ResellStars.ShouldBe(151);
        await Set(0);
        (await Uniques(db).Find(_ => true).SingleAsync()).ResellStars.ShouldBe(0);
        await Set(250);
        await StarsBalanceHelper.AddBalanceAsync(db, Buyer, 500);
        var checkout = new StarGiftCheckout(db, null!, Service(db), null!);
        var invoice = new TInputInvoiceStarGiftResale { Slug = "Lake-1", ToId = new TInputPeerSelf() };
        var buyer = Mock.Of<IRequestInput>(i => i.UserId == Buyer && i.Layer == 229);
        invoice.Message = new TTextWithEntities { Text = new string('x', 129), Entities = [] };
        var tooLong = await StarGiftPaymentForms.IssueAsync(db, Buyer, invoice, 250);
        (await Should.ThrowAsync<RpcException>(() => checkout.PayAsync(buyer, tooLong, invoice)))
            .RpcError.Message.ShouldBe("MESSAGE_TOO_LONG");
        (await StarsBalanceHelper.GetBalanceAsync(db, Buyer)).ShouldBe(500);
        invoice.Message = new TTextWithEntities { Text = "Gift", Entities = [new TMessageEntityBold { Length = 4 }] };
        var wrongCurrency = await StarGiftPaymentForms.IssueAsync(db, Buyer, invoice, 250, "TON");
        await Should.ThrowAsync<RpcException>(() => checkout.PayAsync(buyer, wrongCurrency, invoice));
        var id = await StarGiftPaymentForms.IssueAsync(db, Buyer, invoice, 250);
        await checkout.PayAsync(buyer, id, invoice);
        await Should.ThrowAsync<RpcException>(() => checkout.PayAsync(buyer, id, invoice));
        (await StarsBalanceHelper.GetBalanceAsync(db, Buyer)).ShouldBe(250);
        (await StarsBalanceHelper.GetBalanceAsync(db, Owner)).ShouldBe(200);
        var tx = await db.GetCollection<MongoDB.Bson.BsonDocument>("star-transactions").Find(_ => true).ToListAsync();
        tx.Count.ShouldBe(2);
        tx[0]["TransactionId"].ShouldBe(tx[1]["TransactionId"]);
        (await Uniques(db).Find(_ => true).SingleAsync()).OwnerUserId.ShouldBe(Buyer);
        var delivery = await Saved(db).Find(_ => true).SingleAsync();
        delivery.NameHidden.ShouldBeTrue();
        delivery.MessageText.ShouldBe("Gift");
        delivery.MessageEntities!.ShouldHaveSingleItem().ShouldBeOfType<TMessageEntityBold>().Length.ShouldBe(4);
    }

    [RequiresMongoDbTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Offer_accept_decline_or_expire_settles_once(bool decline, bool expire)
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        await Seed(db, Gift(1));
        await db.GetCollection<StarGiftOfferDocument>("star-gift-offers").InsertOneAsync(new()
        {
            Slug = "Lake-1", PriceAmount = 250, RecipientUserId = Owner, SenderUserId = Buyer,
            MessageId = 44, SenderMessageId = 45, ExpiresAt = expire ? 1 : int.MaxValue
        });
        var service = new StarGiftOfferService(db, null!, null!, Mock.Of<IMessageAppService>(), Mock.Of<IObjectMessageSender>(),
            Service(db), Mock.Of<IStarGiftMessageService>(), NullLogger<StarGiftOfferService>.Instance);
        if (expire) (await service.ExpireDueAsync()).ShouldBe(1);
        else await service.ResolveAsync(input, 44, decline);
        await Should.ThrowAsync<RpcException>(() => service.ResolveAsync(input, 44, decline));
        (await service.ExpireDueAsync()).ShouldBe(0);
        (await StarsBalanceHelper.GetBalanceAsync(db, Owner)).ShouldBe(decline || expire ? 0 : 200);
        (await StarsBalanceHelper.GetBalanceAsync(db, Buyer)).ShouldBe(decline || expire ? 250 : 0);
        (await Uniques(db).Find(_ => true).SingleAsync()).OwnerUserId.ShouldBe(decline || expire ? Owner : Buyer);
    }

    [RequiresMongoDbFact]
    public async Task Auction_raises_by_delta_extends_then_awards_two_rounds_and_refunds_the_loser()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var auctions = db.GetCollection<AuctionDocument>(StarGiftAuctionService.AuctionsCollection);
        await db.GetCollection<StarGiftDocument>("star-gifts").InsertOneAsync(new() { GiftId = 7, IsAuction = true, UpgradeStars = 25, DocumentId = 11, Title = "Lake" });
        await auctions.InsertOneAsync(new()
        {
            GiftId = 7, StartDate = now - 2, NextRoundAt = now + 10, EndDate = now + 500,
            TotalRounds = 2, GiftsLeft = 2, MinBidAmount = 10, GiftsPerRound = 1, RoundExtendWindowSeconds = 60
        });
        var peers = new Mock<IPeerHelper>();
        peers.Setup(p => p.GetPeer(It.IsAny<IInputPeer>(), It.IsAny<long>())).Returns(new Peer(PeerType.Self, 0));
        var service = new StarGiftAuctionService(db, peers.Object, Mock.Of<IQueryProcessor>(), Mock.Of<IMessageAppService>(),
            Mock.Of<IObjectMessageSender>(), Users(), NullLogger<StarGiftAuctionService>.Instance, Mock.Of<IChatConverterService>());
        foreach (var user in new[] { Owner, Buyer, Buyer + 1 })
        {
            await StarsBalanceHelper.AddBalanceAsync(db, user, 500);
            await service.PlaceBidAsync(Mock.Of<IRequestInput>(i => i.UserId == user), new TInputInvoiceStarGiftAuctionBid
            {
                GiftId = 7, Peer = new TInputPeerSelf(), BidAmount = user == Owner ? 100 : user == Buyer ? 200 : 250
            });
        }
        var config = db.GetCollection<UpgradeConfigEntry>("star-gift-upgrade-config");
        await config.InsertManyAsync([
            new() { GiftId = 0, Type = "model", DocumentId = 101 },
            new() { GiftId = 0, Type = "model", DocumentId = 102 },
            new() { GiftId = 0, Type = "pattern", DocumentId = 201 },
            new() { GiftId = 0, Type = "pattern", DocumentId = 202 },
            new() { GiftId = 0, Type = "pattern", DocumentId = 203 },
            new() { GiftId = 0, Type = "backdrop", BackdropId = 1 },
            new() { GiftId = 0, Type = "backdrop", BackdropId = 2 }]);
        var state = await service.GetStateAsync(input, new TInputStarGiftAuction { GiftId = 7 }, 0);
        state.Gift.ToBytes()!.AsMemory().ToTObject<TStarGift>().UpgradeVariants.ShouldBe(2 * 3 * 2);
        await config.InsertManyAsync([
            new() { GiftId = 7, Type = "model", DocumentId = 103 },
            new() { GiftId = 7, Type = "model", DocumentId = 104, Crafted = true }]);
        var active = (TStarGiftActiveAuctions)await service.GetActiveAsync(input, 0);
        active.Auctions.Single().Gift.ToBytes()!.AsMemory().ToTObject<TStarGift>().UpgradeVariants.ShouldBe(1 * 3 * 2);
        var raise = new TInputInvoiceStarGiftAuctionBid { GiftId = 7, UpdateBid = true, BidAmount = 300 };
        (await service.BidPriceAsync(input, raise)).ShouldBe(200);
        await service.PlaceBidAsync(input, raise);
        (await StarsBalanceHelper.GetBalanceAsync(db, Owner)).ShouldBe(200);
        (await auctions.Find(_ => true).SingleAsync()).NextRoundAt.ShouldBeGreaterThan(now + 10);
        for (var round = 1; round <= 2; round++)
        {
            await auctions.UpdateOneAsync(_ => true, Builders<AuctionDocument>.Update.Set(a => a.NextRoundAt, now - 1));
            await service.ProcessDueRoundsAsync();
            (await Saved(db).CountDocumentsAsync(d => d.IsAuction)).ShouldBe(round);
        }
        await service.ProcessDueRoundsAsync();
        (await auctions.Find(_ => true).SingleAsync()).Finished.ShouldBeTrue();
        (await StarsBalanceHelper.GetBalanceAsync(db, Buyer)).ShouldBe(500);
        (await Saved(db).Find(d => d.OwnerUserId == Owner).SingleAsync()).GiftNum.ShouldBe(1);
        (await Saved(db).Find(d => d.OwnerUserId == Buyer + 1).SingleAsync()).GiftNum.ShouldBe(2);
    }

    [RequiresMongoDbFact]
    public async Task Conversion_pays_once_and_enforces_the_deadline()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        await Saved(db).InsertManyAsync([new() { OwnerUserId = Owner, Date = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ConvertStars = 80, MessageId = 1 },
            new() { OwnerUserId = Owner, Date = 1, ConvertStars = 80, MessageId = 2 }]);
        var handler = new ConvertStarGiftHandler(db, Mock.Of<IObjectMessageSender>(), null!, new StarGiftAccessService(db, null!), Mock.Of<IStarGiftMessageService>());
        Task Convert(int id) => handler.HandleAsync(input, new RequestConvertStarGift { Stargift = Ref(id) });
        await Convert(1);
        await Should.ThrowAsync<RpcException>(() => Convert(1));
        await Should.ThrowAsync<RpcException>(() => Convert(2));
        (await StarsBalanceHelper.GetBalanceAsync(db, Owner)).ShouldBe(80);
    }

    [RequiresMongoDbTheory]
    [InlineData(1, 249, true)]
    [InlineData(2, 500, false)]
    [InlineData(3, 749, true)]
    [InlineData(4, 999, true)]
    public async Task Craft_chance_boundaries_and_minted_first_source(int count, int roll, bool wins)
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        var gifts = Enumerable.Range(1, count).Select(i => Gift(i)).ToArray();
        gifts[0].WasOnBlockchain = true;
        await Seed(db, gifts);
        await db.GetCollection<CraftAttributeConfigEntry>("star-gift-craft-config").InsertOneAsync(new()
        {
            GiftId = 7, Type = "model", DocumentId = 1000, RarityPermille = 1000, FileReference = [1, 2]
        });
        var service = Service(db);
        var refs = gifts.Select(g => (IInputSavedStarGift)Ref(g.Num)).ToList();
        await Should.ThrowAsync<RpcException>(() => service.CraftAsync(input, refs, roll));
        await Uniques(db).UpdateManyAsync(_ => true, Builders<UniqueStarGiftDocument>.Update.Set(d => d.WasOnBlockchain, false));
        var result = await service.CraftAsync(input, refs, roll);
        if (wins) result.ShouldBeNull();
        else result.ShouldBeOfType<TUpdates>().Updates.Single().ShouldBeOfType<TUpdateStarGiftCraftFail>();
        (await Uniques(db).CountDocumentsAsync(d => d.Burned)).ShouldBe(count - (wins ? 1 : 0));
        (await Saved(db).CountDocumentsAsync(_ => true)).ShouldBe(wins ? 1 : 0);
    }

    [RequiresMongoDbFact]
    public async Task Global_models_need_registration_and_scoped_models_take_priority()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        var gift = new StarGiftDocument { GiftId = 7, DocumentId = 11 };
        var models = db.GetCollection<CraftAttributeConfigEntry>("star-gift-craft-config");
        await models.InsertOneAsync(new() { Type = "model", DocumentId = 999, RarityPermille = 100 });
        async Task<long[]> Ids() => (await UpgradeAttributeHelper.GetAllAsync(db, gift)).OfType<TStarGiftAttributeModel>()
            .Where(m => m.Crafted).Select(m => ((TDocument)m.Document).Id).ToArray();
        (await Ids()).ShouldBeEmpty();
        await models.InsertOneAsync(new() { GiftId = 7, Type = "model", DocumentId = 456, RarityPermille = 100 });
        (await Ids()).ShouldBe([456L]);
    }

    [RequiresMongoDbFact]
    public async Task Prepaid_upgrade_preserves_number_and_has_no_transfer_fee()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        await db.GetCollection<StarGiftDocument>("star-gifts").InsertOneAsync(new()
            { GiftId = 7, Stars = 100, UpgradeStars = 50, Title = "Lake", DocumentId = 11 });
        await Saved(db).InsertOneAsync(new()
            { OwnerUserId = Buyer, FromUserId = Owner, GiftId = 7, GiftNum = 42, PrepaidUpgradeHash = "gift", MessageId = 10, MessageText = "Hello" });
        var service = Service(db);
        var receiver = Mock.Of<IRequestInput>(i => i.UserId == Buyer);
        var to = new TInputPeerUser { UserId = Buyer };
        await StarsBalanceHelper.AddBalanceAsync(db, Owner, 100);
        await service.PrepayUpgradeAsync(input, to, "gift");
        await Should.ThrowAsync<RpcException>(() => service.PrepayUpgradeAsync(input, to, "gift"));
        (await service.UpgradePriceAsync(receiver, Ref(10))).ShouldBe(0);
        await service.UpgradeAsync(receiver, Ref(10), true, false);
        var unique = await Uniques(db).Find(_ => true).SingleAsync();
        unique.Slug.ShouldBe("Lake-42");
        unique.TransferStars.ShouldBe(0);
        var upgraded = await Saved(db).Find(doc => doc.IsUnique).SingleAsync();
        upgraded.OwnerUserId.ShouldBe(Buyer);
        upgraded.FromUserId.ShouldBe(0);
        upgraded.MessageText.ShouldBeNull();
        var builder = await SavedStarGiftTlBuilder.CreateAsync(db, [upgraded]);
        var saved = await builder.BuildAsync(upgraded, true);
        saved.FromId.ShouldBeNull();
        var original = saved.Gift.ShouldBeOfType<TStarGiftUnique>().Attributes.OfType<TStarGiftAttributeOriginalDetails>().Single();
        original.SenderId.ShouldBeOfType<TPeerUser>().UserId.ShouldBe(Owner);
        original.Message.ShouldBeOfType<TTextWithEntities>().Text.ShouldBe("Hello");
        (await StarsBalanceHelper.GetBalanceAsync(db, Owner)).ShouldBe(50);
        (await StarsBalanceHelper.GetBalanceAsync(db, Buyer)).ShouldBe(0);
        CollectibleEmojiStatusHelper.ToEmojiStatus(unique).Slug.ShouldBe(unique.Slug);
    }

    [RequiresMongoDbFact]
    public async Task Legacy_upgrade_does_not_report_a_transfer_but_a_received_collectible_does()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        await Seed(db, Gift(1));
        var doc = await Saved(db).Find(_ => true).SingleAsync();
        doc.FromUserId = Buyer;
        doc.MessageText = "Hello";
        doc.UpgradedFromMessageId = 10;
        var builder = await SavedStarGiftTlBuilder.CreateAsync(db, [doc]);
        foreach (var viewerIsOwner in new[] { true, false })
        {
            var upgraded = await builder.BuildAsync(doc, viewerIsOwner);
            upgraded.FromId.ShouldBeNull();
            upgraded.Message.ShouldBeNull();
        }

        doc.UpgradedFromMessageId = 0;
        var transferred = await builder.BuildAsync(doc, true);
        transferred.FromId.ShouldBeOfType<TPeerUser>().UserId.ShouldBe(Buyer);
        transferred.Message.ShouldBeOfType<TTextWithEntities>().Text.ShouldBe("Hello");
    }

    [RequiresMongoDbFact]
    public async Task Pinning_displays_the_gift_and_hiding_unpins_it()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        await Seed(db, Gift(1));
        var access = new StarGiftAccessService(db, null!);
        await new ToggleStarGiftsPinnedToTopHandler(db, access).HandleAsync(input,
            new RequestToggleStarGiftsPinnedToTop { Peer = new TInputPeerSelf(), Stargift = [Ref(1)] });
        (await Saved(db).Find(_ => true).SingleAsync()).PinnedToTop.ShouldBeTrue();
        await new SaveStarGiftHandler(db, access, Mock.Of<IStarGiftMessageService>()).HandleAsync(input,
            new RequestSaveStarGift { Stargift = Ref(1), Unsave = true });
        var hidden = await Saved(db).Find(_ => true).SingleAsync();
        hidden.Saved.ShouldBeFalse();
        hidden.PinnedToTop.ShouldBeFalse();
    }
}
