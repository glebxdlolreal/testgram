using System.Net;
using System.Text;
using System.Text.Json;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.PaidMedia;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.StarsSubscriptions;
using MyTelegram.Messenger.Services.TwoFactor;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Payments;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Payments;

public class Track3PaymentsStarRefTests
{
    private const long UserId = 2_300_001;
    private const long OtherUserId = 2_300_002;
    private const long BotUserId = 2_300_010;
    private const long ChannelId = 800_000_300_001;

    private static IRequestInput CreateInput(long userId = UserId)
    {
        var input = new Mock<IRequestInput>(MockBehavior.Loose);
        input.SetupGet(x => x.UserId).Returns(userId);
        input.SetupGet(x => x.PermAuthKeyId).Returns(7001);
        input.SetupGet(x => x.AccessHashKeyId).Returns(7001);
        input.SetupGet(x => x.ReqMsgId).Returns(8001);
        input.SetupGet(x => x.Layer).Returns(237);
        return input.Object;
    }

    private static async Task<TResult> InvokeAsync<TRequest, TResult>(
        IObjectHandler handler,
        IRequestInput input,
        TRequest request)
        where TRequest : IObject
    {
        var raw = await handler.HandleAsync(input, request);
        var rpc = raw.ShouldBeOfType<TRpcResult>();
        return rpc.Result.ShouldBeOfType<TResult>();
    }

    // --- 1. StarRef end-to-end ---

    [RequiresMongoDbFact]
    public async Task StarRef_extracts_tgr_prefix_checks_peer_ownership_cascades_revocation_and_computes_real_revenue()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Prefix stripping
        StarRefAffiliateHelper.ExtractLinkId("_tgr_abc123").ShouldBe("abc123");
        StarRefAffiliateHelper.ExtractLinkId("plain_xyz").ShouldBe("plain_xyz");

        // Seed affiliate program & 30-day revenue transactions for BotUserId
        await mongo.Database.GetCollection<BsonDocument>("star_ref_programs").InsertOneAsync(new BsonDocument
        {
            ["bot_id"] = BotUserId,
            ["commission_permille"] = 100,
            ["duration_months"] = 12,
            ["date"] = now - 100
        });
        await mongo.Database.GetCollection<BsonDocument>("star-transactions").InsertManyAsync(
        [
            new BsonDocument
            {
                ["UserId"] = BotUserId,
                ["Amount"] = 900L,
                ["PeerUserId"] = 5001L,
                ["Date"] = now - 29 * 86_400
            },
            new BsonDocument
            {
                ["UserId"] = BotUserId,
                ["Amount"] = 900L,
                ["PeerUserId"] = 5002L,
                ["Date"] = now - 3600
            }
        ]);

        // GetSuggestedStarRefBots computes real DailyRevenuePerUser (1800 / (2 * 29) ~= 31, not hardcoded 100!)
        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(p => p.GetPeer(It.IsAny<IInputPeer>(), UserId))
            .Returns((IInputPeer p, long u) => p is TInputPeerUser pu
                ? new Peer(PeerType.User, pu.UserId)
                : new Peer(PeerType.Self, u));

        var botReadModel = new Mock<IUserReadModel>(MockBehavior.Loose);
        botReadModel.SetupGet(u => u.UserId).Returns(BotUserId);
        botReadModel.SetupGet(u => u.Bot).Returns(true);
        botReadModel.SetupGet(u => u.FirstName).Returns("ShopBot");
        botReadModel.SetupGet(u => u.UserName).Returns("shop_bot");

        var qp = new Mock<IQueryProcessor>();
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetUsersByUserIdListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<IUserReadModel>)[botReadModel.Object]);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetUserByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(botReadModel.Object);

        var userConverter = new Mock<IUserConverterService>();
        userConverter.Setup(u => u.ToUser(
                It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<IUserReadModel>(),
                It.IsAny<IReadOnlyCollection<IPhotoReadModel>?>(), It.IsAny<IContactReadModel?>(),
                It.IsAny<IContactReadModel?>(), It.IsAny<IReadOnlyCollection<IPrivacyReadModel>?>()))
            .Returns(new TUser { Id = BotUserId, Bot = true, FirstName = "ShopBot" });

        var suggestedHandler = new GetSuggestedStarRefBotsHandler(
            mongo.Database, peerHelper.Object, qp.Object, userConverter.Object);

        var suggested = await InvokeAsync<RequestGetSuggestedStarRefBots, TSuggestedStarRefBots>(
            suggestedHandler, CreateInput(UserId), new RequestGetSuggestedStarRefBots
            {
                Peer = new TInputPeerSelf(),
                OrderByDate = true,
                Limit = 10
            });
        suggested.Count.ShouldBe(1);
        var program = suggested.SuggestedBots.ShouldHaveSingleItem().ShouldBeOfType<TStarRefProgram>();
        program.DailyRevenuePerUser.ShouldNotBeNull();
        program.DailyRevenuePerUser!.Amount.ShouldBeInRange(30, 32); // real 30-day revenue / user / day (not hardcoded 100!)

        // ConnectStarRefBot rejects connecting on behalf of another user
        var connectHandler = new ConnectStarRefBotHandler(
            mongo.Database, peerHelper.Object, qp.Object, userConverter.Object);

        var notOwnerErr = await Should.ThrowAsync<RpcException>(() => connectHandler.HandleAsync(
            CreateInput(UserId),
            new RequestConnectStarRefBot
            {
                Peer = new TInputPeerUser { UserId = OtherUserId, AccessHash = 1 },
                Bot = new TInputUser { UserId = BotUserId, AccessHash = 1 }
            }));
        notOwnerErr.RpcError.Message.ShouldBe("PEER_ID_INVALID");

        // Connect for self succeeds
        var connected = await InvokeAsync<RequestConnectStarRefBot, TConnectedStarRefBots>(
            connectHandler, CreateInput(UserId), new RequestConnectStarRefBot
            {
                Peer = new TInputPeerSelf(),
                Bot = new TInputUser { UserId = BotUserId, AccessHash = 1 }
            });
        var botConn = connected.ConnectedBots.ShouldHaveSingleItem().ShouldBeOfType<TConnectedBotStarRef>();
        var linkId = botConn.Url.Split("_tgr_").Last();

        // Seed a referral linked to this connection and verify lookup + revocation cascade
        await mongo.Database.GetCollection<BsonDocument>("star_referrals").InsertOneAsync(new BsonDocument
        {
            ["user_id"] = OtherUserId,
            ["bot_id"] = BotUserId,
            ["link_id"] = linkId,
            ["affiliate_peer_id"] = UserId,
            ["affiliate_peer_type"] = (int)PeerType.User,
            ["commission_permille"] = 100,
            ["revoked"] = false,
            ["date"] = now
        });

        var activeRef = await StarRefAffiliateHelper.ResolveAffiliateAsync(mongo.Database, OtherUserId, BotUserId, 1000);
        activeRef.Amount.ShouldBe(100);
        activeRef.PeerId.ShouldBe(UserId);

        // Revoking via EditConnectedStarRefBot cascades revoked=true to star_referrals
        var editHandler = new EditConnectedStarRefBotHandler(
            mongo.Database, peerHelper.Object, Mock.Of<IChannelAppService>(), qp.Object, userConverter.Object);
        await InvokeAsync<RequestEditConnectedStarRefBot, TConnectedStarRefBots>(
            editHandler, CreateInput(UserId), new RequestEditConnectedStarRefBot
            {
                Peer = new TInputPeerSelf(),
                Link = botConn.Url,
                Revoked = true
            });

        var afterRevoke = await StarRefAffiliateHelper.ResolveAffiliateAsync(mongo.Database, OtherUserId, BotUserId, 1000);
        afterRevoke.Amount.ShouldBe(0);
    }

    // --- 2. PremiumCardCheckout (saved credentials, Apple/Google Pay, requires_action, TipAmount) ---

    [RequiresMongoDbFact]
    public async Task PremiumCardCheckout_supports_saved_card_ApplePay_TipAmount_and_requires_action()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var serverOpts = new MyTelegramMessengerServerOptions
        {
            Stripe = new StripeConfig { SecretKey = "sk_test_mock", PublishableKey = "pk_test_mock" }
        };

        var stripe = new Mock<IStripeApiClient>();
        stripe.Setup(s => s.CreatePaymentIntentAsync("sk_test_mock", 500, "USD", It.IsAny<string>()))
            .ReturnsAsync(("pi_123_secret_abc", "pi_123"));
        stripe.Setup(s => s.GetPaymentIntentAsync("sk_test_mock", "pi_123"))
            .ReturnsAsync(new StripePaymentIntentState("requires_payment_method", 500, "USD"));
        stripe.Setup(s => s.UpdatePaymentIntentAmountAsync("sk_test_mock", "pi_123", 650, "USD"))
            .Returns(Task.CompletedTask);
        stripe.Setup(s => s.CreatePaymentMethodFromTokenAsync("sk_test_mock", "tok_apple_1"))
            .ReturnsAsync("pm_apple_1");
        stripe.Setup(s => s.ConfirmPaymentIntentAsync("sk_test_mock", "pi_123", "pm_apple_1", null))
            .ReturnsAsync(new StripePaymentIntentState("requires_action", 650, "USD", "https://hooks.stripe.com/3ds/123", "pm_apple_1"));

        var twoFactor = new TwoFactorService(mongo.Database, null!);
        var checkout = new PremiumCardCheckout(
            mongo.Database,
            Microsoft.Extensions.Options.Options.Create(serverOpts),
            NullLogger<PremiumCardCheckout>.Instance,
            twoFactor,
            stripe.Object);

        var form = await checkout.CreateAsync(
            UserId, 500, "USD", "Test Invoice",
            doc => doc.PremiumKind = PremiumCardCheckout.KindThirdPartyBotInvoice);
        var intent = await checkout.FindAsync(form.FormId, UserId);

        // Apple Pay + 150 tip -> updates amount to 650 and returns VerificationUrl on requires_action!
        var charge = await checkout.ChargeAsync(
            intent,
            new TInputPaymentCredentialsApplePay { PaymentData = new TDataJSON { Data = "{\"id\":\"tok_apple_1\"}" } },
            tipAmount: 150);

        charge.ShouldNotBeNull();
        charge.Verified.ShouldBeFalse();
        charge.VerificationUrl.ShouldBe("https://hooks.stripe.com/3ds/123");
        stripe.Verify(s => s.UpdatePaymentIntentAmountAsync("sk_test_mock", "pi_123", 650, "USD"), Times.Once);

        // Saved credentials with CustomerId
        var savedDocId = ObjectId.GenerateNewId();
        await mongo.Database.GetCollection<SavedPaymentCredentialDocument>("saved-payment-credentials").InsertOneAsync(
            new SavedPaymentCredentialDocument
            {
                Id = savedDocId,
                UserId = UserId,
                PaymentMethodId = "pm_saved_99",
                CustomerId = "cus_99",
                Title = "Visa *4242"
            });

        stripe.Setup(s => s.CreatePaymentIntentAsync("sk_test_mock", 1000, "USD", It.IsAny<string>()))
            .ReturnsAsync(("pi_456_secret", "pi_456"));
        stripe.Setup(s => s.GetPaymentIntentAsync("sk_test_mock", "pi_456"))
            .ReturnsAsync(new StripePaymentIntentState("requires_payment_method", 1000, "USD"));
        stripe.Setup(s => s.ConfirmPaymentIntentAsync("sk_test_mock", "pi_456", "pm_saved_99", "cus_99"))
            .ReturnsAsync(new StripePaymentIntentState("succeeded", 1000, "USD", null, "pm_saved_99"));

        var form2 = await checkout.CreateAsync(
            UserId, 1000, "USD", "Saved Card Invoice",
            doc => doc.PremiumKind = PremiumCardCheckout.KindThirdPartyBotInvoice);
        var intent2 = await checkout.FindAsync(form2.FormId, UserId);
        var saved = new TInputPaymentCredentialsSaved { Id = "pm_saved_99" };
        var rejected = await Should.ThrowAsync<RpcException>(() => checkout.ChargeAsync(intent2, saved));
        rejected.RpcError.Message.ShouldBe("TMP_PASSWORD_INVALID");
        saved.TmpPassword = (await twoFactor.CreateTmpPasswordAsync(OtherUserId, 60)).TmpPassword;
        rejected = await Should.ThrowAsync<RpcException>(() => checkout.ChargeAsync(intent2, saved));
        rejected.RpcError.Message.ShouldBe("TMP_PASSWORD_INVALID");
        stripe.Verify(s => s.GetPaymentIntentAsync("sk_test_mock", "pi_456"), Times.Never);
        saved.TmpPassword = (await twoFactor.CreateTmpPasswordAsync(UserId, 60)).TmpPassword;
        var savedCharge = await checkout.ChargeAsync(intent2, saved);

        savedCharge.ShouldNotBeNull();
        savedCharge.Verified.ShouldBeTrue();
        savedCharge.VerificationUrl.ShouldBeNull();
        savedCharge.StripeCustomerId.ShouldBe("cus_99");
        stripe.Verify(s => s.ConfirmPaymentIntentAsync("sk_test_mock", "pi_456", "pm_saved_99", "cus_99"), Times.Once);
    }

    [RequiresMongoDbFact]
    public async Task Stripe_form_offers_2fa_setup_then_only_the_callers_saved_cards()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var options = Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions
        {
            Stripe = new StripeConfig { SecretKey = "sk_test_mock", PublishableKey = "pk_test_mock" }
        });
        await BotInvoiceHelper.SaveAsync(mongo.Database, new BotInvoiceDocument
        {
            Slug = "order", Id = BotInvoiceHelper.MakeSlugId("order"), BotId = BotUserId
        });
        var cards = mongo.Database.GetCollection<SavedPaymentCredentialDocument>("saved-payment-credentials");
        await cards.InsertManyAsync([
            new() { UserId = UserId, CustomerId = "cus_1", PaymentMethodId = "pm_1", Title = "Visa *4242" },
            new() { UserId = OtherUserId, CustomerId = "cus_2", PaymentMethodId = "pm_2", Title = "Visa *1111" }
        ]);
        var twoFactor = new Mock<ITwoFactorService>();
        var bot = new Mock<IPremiumBotService>();
        bot.Setup(x => x.IsPremiumBotInvoice(It.IsAny<BotInvoiceDocument>())).Returns(true);
        bot.Setup(x => x.BuildPaymentFormAsync(It.IsAny<IRequestInput>(), It.IsAny<BotInvoiceDocument>()))
            .ReturnsAsync(() => new TPaymentForm { NativeProvider = "stripe" });
        var handler = new GetPaymentFormHandler(mongo.Database, options, new PeerHelper(), Mock.Of<IQueryProcessor>(),
            Mock.Of<IUserConverterService>(), NullLogger<GetPaymentFormHandler>.Instance,
            Microsoft.Extensions.Options.Options.Create(new MyTelegram.Messenger.Options.PremiumOptions()),
            Mock.Of<IPremiumPurchaseGate>(), Mock.Of<IPremiumCardCheckout>(), bot.Object,
            Mock.Of<IStarsPurchaseGate>(), Mock.Of<IPurchasePricing>(), Mock.Of<IStarsSubscriptionFormService>(),
            Mock.Of<IStarGiftPurchaseService>(), Mock.Of<IStarGiftCollectibleService>(), Mock.Of<IStarGiftAuctionService>(),
            Mock.Of<IPaidMediaService>(), twoFactor.Object);
        Task<TPaymentForm> Form() => InvokeAsync<RequestGetPaymentForm, TPaymentForm>(handler, CreateInput(),
            new RequestGetPaymentForm { Invoice = new TInputInvoiceSlug { Slug = "order" } });
        var missing = await Form();
        missing.PasswordMissing.ShouldBeTrue();
        missing.CanSaveCredentials.ShouldBeFalse();
        missing.SavedCredentials.ShouldBeNull();
        twoFactor.Setup(x => x.HasPasswordAsync(UserId)).ReturnsAsync(true);
        var enabled = await Form();
        enabled.PasswordMissing.ShouldBeFalse();
        enabled.CanSaveCredentials.ShouldBeTrue();
        var card = enabled.SavedCredentials!.Single().ShouldBeOfType<TPaymentSavedCredentialsCard>();
        card.Id.ShouldBe("pm_1");
        card.Title.ShouldBe("Visa *4242");
    }

    [RequiresMongoDbTheory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Card_storage_requires_consent_and_success_even_after_3ds(bool save, bool redirect)
    {
        using var mongo = EmbeddedMongoServer.Start();
        var options = Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions
        {
            Stripe = new StripeConfig { SecretKey = "sk_test_mock", PublishableKey = "pk_test_mock" }
        });
        var stripe = new Mock<IStripeApiClient>();
        var twoFactor = new Mock<ITwoFactorService>();
        var checkout = new PremiumCardCheckout(mongo.Database, options, NullLogger<PremiumCardCheckout>.Instance,
            twoFactor.Object, stripe.Object);
        var input = CreateInput();
        var getInfo = new GetSavedInfoHandler(mongo.Database);
        Task<TSavedInfo> Info(long userId) => InvokeAsync<RequestGetSavedInfo, TSavedInfo>(
            getInfo, CreateInput(userId), new RequestGetSavedInfo());
        stripe.Setup(s => s.CreatePaymentIntentAsync("sk_test_mock", 500, "USD", "Order"))
            .ReturnsAsync(("secret", "pi_order"));
        var form = await checkout.CreateAsync(UserId, 500, "USD", "Order",
            doc => doc.PremiumKind = PremiumCardCheckout.KindThirdPartyBotInvoice);
        var intent = await checkout.FindAsync(form.FormId, UserId);
        var credentials = new TInputPaymentCredentials { Save = save, Data = new TDataJSON { Data = "{\"id\":\"tok_order\"}" } };
        if (save)
        {
            var error = await Should.ThrowAsync<RpcException>(() => checkout.ChargeAsync(intent, credentials));
            error.RpcError.Message.ShouldBe("PASSWORD_MISSING");
            twoFactor.Setup(x => x.HasPasswordAsync(UserId)).ReturnsAsync(true);
        }

        stripe.Setup(s => s.GetPaymentIntentAsync("sk_test_mock", "pi_order"))
            .ReturnsAsync(new StripePaymentIntentState("requires_payment_method", 500, "USD"));
        stripe.Setup(s => s.CreateCustomerAsync("sk_test_mock", It.IsAny<string>())).ReturnsAsync("cus_order");
        stripe.Setup(s => s.CreatePaymentMethodFromTokenAsync("sk_test_mock", "tok_order")).ReturnsAsync("pm_order");
        stripe.Setup(s => s.GetPaymentMethodTitleAsync("sk_test_mock", "pm_order")).ReturnsAsync("Visa *4242");
        var paid = new StripePaymentIntentState("succeeded", 500, "USD", null, "pm_order", save ? "cus_order" : null);
        stripe.Setup(s => s.ConfirmPaymentIntentAsync("sk_test_mock", "pi_order", "pm_order", null))
            .ReturnsAsync(redirect ? paid with { Status = "requires_action", NextActionUrl = "https://example.org/verify" } : paid);
        var result = await checkout.ChargeAsync(intent, credentials);
        if (redirect)
        {
            result.Verified.ShouldBeFalse();
            (await Info(UserId)).HasSavedCredentials.ShouldBeFalse();
            stripe.Setup(s => s.GetPaymentIntentAsync("sk_test_mock", "pi_order")).ReturnsAsync(paid);
            intent = await checkout.FindAsync(form.FormId, UserId);
            credentials.Save = false;
            result = await checkout.ChargeAsync(intent, credentials);
        }

        result.Verified.ShouldBeTrue();
        stripe.Verify(s => s.ConfirmPaymentIntentAsync("sk_test_mock", "pi_order", "pm_order", null), Times.Once);
        stripe.Verify(s => s.SaveCardForFutureUsageAsync("sk_test_mock", "pi_order", "cus_order"),
            save ? Times.Once() : Times.Never());
        (await Info(UserId)).HasSavedCredentials.ShouldBe(save);
        (await Info(OtherUserId)).HasSavedCredentials.ShouldBeFalse();
        if (save)
        {
            var card = await mongo.Database.GetCollection<SavedPaymentCredentialDocument>("saved-payment-credentials")
                .Find(x => x.UserId == UserId).SingleAsync();
            card.CustomerId.ShouldBe("cus_order");
            card.PaymentMethodId.ShouldBe("pm_order");
            card.Title.ShouldBe("Visa *4242");
            await InvokeAsync<RequestClearSavedInfo, TBoolTrue>(new ClearSavedInfoHandler(mongo.Database),
                input, new RequestClearSavedInfo { Credentials = true });
            (await Info(UserId)).HasSavedCredentials.ShouldBeFalse();
        }
    }

    // --- 3. StoreReceiptVerifier (unconfigured honest failure, mocked Apple/Google HTTP, replay guard) ---

    [RequiresMongoDbFact]
    public async Task StoreReceiptVerifier_handles_unconfigured_mocked_GooglePlay_and_replay_protection()
    {
        using var mongo = EmbeddedMongoServer.Start();

        // Unconfigured -> IsConfigured = false, IsVerified = false
        var unconfigured = new StoreReceiptVerifier(
            Microsoft.Extensions.Options.Options.Create(new StoreIapOptions()));
        var unconfRes = await unconfigured.VerifyGooglePlayAsync("{\"productId\":\"stars_100\",\"purchaseToken\":\"tok1\"}");
        unconfRes.IsConfigured.ShouldBeFalse();
        unconfRes.IsVerified.ShouldBeFalse();

        // Configured Google Play with mocked HTTP returning purchaseState = 0 (purchased)
        var handler = new StubHttpMessageHandler(req =>
        {
            var body = JsonSerializer.Serialize(new
            {
                purchaseState = 0,
                orderId = "GPA.1234-5678-9012"
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        var configured = new StoreReceiptVerifier(
            Microsoft.Extensions.Options.Options.Create(new StoreIapOptions
            {
                Google = new GooglePlayIapOptions
                {
                    Enabled = true,
                    PackageName = "org.testgram.app",
                    AccessToken = "mock-oauth-token"
                }
            }),
            handler);

        var ok = await configured.VerifyGooglePlayAsync("{\"productId\":\"stars_100\",\"purchaseToken\":\"tok_valid\"}");
        ok.IsConfigured.ShouldBeTrue();
        ok.IsVerified.ShouldBeTrue();
        ok.TransactionId.ShouldBe("GPA.1234-5678-9012");

        // Replay guard: first claim succeeds, second claim fails!
        (await configured.TryClaimTransactionAsync(mongo.Database, "google_play", ok.TransactionId!, UserId, ok.ProductId))
            .ShouldBeTrue();
        (await configured.TryClaimTransactionAsync(mongo.Database, "google_play", ok.TransactionId!, UserId, ok.ProductId))
            .ShouldBeFalse();
    }

    // --- 4. GetUniqueStarGiftValueInfoHandler (TON resale + real AveragePrice/LastSale) ---

    [RequiresMongoDbFact]
    public async Task GetUniqueStarGiftValueInfo_supports_TON_resale_and_computes_real_sale_statistics()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        await mongo.Database.GetCollection<UniqueStarGiftDocument>("unique-star-gifts").InsertManyAsync(
        [
            new UniqueStarGiftDocument
            {
                UniqueId = 1,
                GiftId = 500,
                Slug = "PlushPepe-1",
                OwnerUserId = UserId,
                Date = now - 86_400,
                InitialSaleStars = 1000,
                ResellTon = 5_000_000_000L // 5 TON in nanotons
            },
            new UniqueStarGiftDocument
            {
                UniqueId = 2,
                GiftId = 500,
                Slug = "PlushPepe-2",
                OwnerUserId = OtherUserId,
                Date = now - 86_400,
                InitialSaleStars = 1000,
                ResellTon = 8_000_000_000L // 8 TON
            }
        ]);

        // Seed 2 TON resale transactions matching exact StargiftResale/StargiftSlug schema
        await mongo.Database.GetCollection<BsonDocument>("ton-transactions").InsertManyAsync(
        [
            new BsonDocument
            {
                ["TransactionId"] = "ton_resale_1",
                ["Amount"] = -4_000_000_000L,
                ["Date"] = now - 3600,
                ["StargiftResale"] = true,
                ["StargiftSlug"] = "PlushPepe-1"
            },
            new BsonDocument
            {
                ["TransactionId"] = "ton_resale_2",
                ["Amount"] = -6_000_000_000L,
                ["Date"] = now - 1200,
                ["StargiftResale"] = true,
                ["StargiftSlug"] = "PlushPepe-2"
            }
        ]);

        var handler = new GetUniqueStarGiftValueInfoHandler(mongo.Database);
        var info = await InvokeAsync<RequestGetUniqueStarGiftValueInfo, TUniqueStarGiftValueInfo>(
            handler, CreateInput(UserId), new RequestGetUniqueStarGiftValueInfo { Slug = "PlushPepe-1" });

        info.Currency.ShouldBe("TON");
        info.ListedCount.ShouldBe(2);
        info.FloorPrice.ShouldBe(5_000_000_000L);
        info.AveragePrice.ShouldBe(5_000_000_000L);
        info.LastSaleDate.ShouldBe(now - 3600);
        info.LastSalePrice.ShouldBe(4_000_000_000L);
        info.LastSaleOnFragment.ShouldBeFalse();
    }

    // --- 5. GetStarGiftUpgradePreviewHandler (stepped Prices/NextPrices) ---

    [RequiresMongoDbFact]
    public async Task GetStarGiftUpgradePreview_returns_configurable_stepped_Prices_and_NextPrices()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await mongo.Database.GetCollection<StarGiftDocument>("star-gifts").InsertOneAsync(new StarGiftDocument
        {
            GiftId = 777,
            Stars = 500,
            UpgradeStars = 1000
        });

        var opts = Microsoft.Extensions.Options.Options.Create(new StarGiftUpgradeOptions
        {
            DefaultSteps =
            [
                new StarGiftUpgradeStepConfig { OffsetSeconds = 0, UpgradeStars = 1000 },
                new StarGiftUpgradeStepConfig { OffsetSeconds = 3600, UpgradeStars = 500 },
                new StarGiftUpgradeStepConfig { OffsetSeconds = 86_400, UpgradeStars = 250 }
            ]
        });

        var handler = new GetStarGiftUpgradePreviewHandler(mongo.Database, opts);
        var preview = await InvokeAsync<RequestGetStarGiftUpgradePreview, TStarGiftUpgradePreview>(
            handler, CreateInput(UserId), new RequestGetStarGiftUpgradePreview { GiftId = 777 });

        preview.Prices.Count.ShouldBe(3);
        preview.Prices[0].UpgradeStars.ShouldBe(1000);
        preview.Prices[1].UpgradeStars.ShouldBe(500);
        preview.Prices[2].UpgradeStars.ShouldBe(250);
        preview.NextPrices.Count.ShouldBe(2);
    }

    // --- 6. GetStarsRevenueWithdrawalUrlHandler (configured pending hold vs unconfigured UNSUPPORTED) ---

    [RequiresMongoDbFact]
    public async Task GetStarsRevenueWithdrawalUrl_records_pending_hold_when_configured_and_throws_UNSUPPORTED_otherwise()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(p => p.GetPeer(It.IsAny<IInputPeer>(), UserId)).Returns(new Peer(PeerType.Self, UserId));

        var twoFactor = new Mock<ITwoFactorService>();
        twoFactor.Setup(t => t.GetPasswordAsync(UserId)).ReturnsAsync(new UserPasswordDocument
        {
            Id = UserId,
            PasswordUpdatedAt = DateTime.UtcNow.AddDays(-30)
        });
        twoFactor.Setup(t => t.GetUserIdBySrpIdAsync(1)).ReturnsAsync(UserId);
        twoFactor.Setup(t => t.VerifySrpAsync(UserId, 1, It.IsAny<byte[]>(), It.IsAny<byte[]>())).ReturnsAsync(true);

        var appCfg = new Mock<IAppConfigHelper>();
        appCfg.Setup(c => c.GetAppConfig()).Returns(new TJsonObject
        {
            Value =
            [
                new TJsonObjectValue { Key = "stars_revenue_withdrawal_min", Value = new TJsonNumber { Value = 1000 } }
            ]
        });

        var qp = new Mock<IQueryProcessor>();
        var device = new Mock<IDeviceReadModel>(MockBehavior.Loose);
        device.SetupGet(d => d.DateCreated).Returns((int)DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeSeconds());
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetDeviceByAuthKeyIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(device.Object);

        // Seed Star balance with 5000 Stars via StarsBalanceHelper ("star-balances")
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, UserId, 5000L);

        // 1. Unconfigured WithdrawalUrl -> 400 UNSUPPORTED and balance untouched
        var unconfMonitor = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        unconfMonitor.SetupGet(m => m.CurrentValue).Returns(new MyTelegramMessengerServerOptions());

        var unconfHandler = new GetStarsRevenueWithdrawalUrlHandler(
            mongo.Database, peerHelper.Object, qp.Object, twoFactor.Object, appCfg.Object,
            NullLogger<GetStarsRevenueWithdrawalUrlHandler>.Instance, unconfMonitor.Object);

        var unsupported = await Should.ThrowAsync<RpcException>(() => unconfHandler.HandleAsync(
            CreateInput(UserId),
            new RequestGetStarsRevenueWithdrawalUrl
            {
                Peer = new TInputPeerSelf(),
                Amount = 1500,
                Password = new TInputCheckPasswordSRP { SrpId = 1, A = new byte[] { 1 }, M1 = new byte[] { 2 } }
            }));
        unsupported.RpcError.Message.ShouldBe("UNSUPPORTED");

        // 2. Configured WithdrawalUrl -> atomic debit (5000 -> 3500) + pending withdrawal transaction
        var confMonitor = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        confMonitor.SetupGet(m => m.CurrentValue).Returns(new MyTelegramMessengerServerOptions
        {
            Stars = new StarsConfig { WithdrawalUrl = "https://fragment.example/withdraw" }
        });

        var confHandler = new GetStarsRevenueWithdrawalUrlHandler(
            mongo.Database, peerHelper.Object, qp.Object, twoFactor.Object, appCfg.Object,
            NullLogger<GetStarsRevenueWithdrawalUrlHandler>.Instance, confMonitor.Object);

        var result = await InvokeAsync<RequestGetStarsRevenueWithdrawalUrl, TStarsRevenueWithdrawalUrl>(
            confHandler,
            CreateInput(UserId),
            new RequestGetStarsRevenueWithdrawalUrl
            {
                Peer = new TInputPeerSelf(),
                Amount = 1500,
                Password = new TInputCheckPasswordSRP { SrpId = 1, A = new byte[] { 1 }, M1 = new byte[] { 2 } }
            });
        result.Url.ShouldStartWith("https://fragment.example/withdraw");

        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserId)).ShouldBe(3500L);

        var pendingTx = await mongo.Database.GetCollection<BsonDocument>("star-transactions")
            .Find(Builders<BsonDocument>.Filter.Eq("UserId", UserId) & Builders<BsonDocument>.Filter.Eq("Pending", true))
            .FirstOrDefaultAsync();
        pendingTx.ShouldNotBeNull();
        pendingTx["Amount"].ToInt64().ShouldBe(-1500L);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
