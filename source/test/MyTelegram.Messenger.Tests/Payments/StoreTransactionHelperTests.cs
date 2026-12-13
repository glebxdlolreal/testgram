using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Moq;
using MyTelegram.Abstractions;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Schema;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Payments;

/// <summary>
/// Verifies that unverifiable store and card purchases are always refused with
/// <c>PAYMENT_PROVIDER_INVALID</c>, while verified Stars credits update balances properly.
/// </summary>
public class StoreTransactionHelperTests
{
    private const long UserId = 2010001;

    [RequiresMongoDbFact]
    public async Task Verified_stars_credit_updates_balance_and_peer_kind()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var sender = new Mock<IObjectMessageSender>(MockBehavior.Loose);

        await StoreTransactionHelper.CreditStarsAsync(
            mongo.Database, sender.Object, UserId, 500, "Stripe top-up: 500 stars",
            StoreTransactionHelper.PeerKindFor("playmarket"));

        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserId)).ShouldBe(500);
        StoreTransactionHelper.PeerKindFor("appstore").ShouldBe(StarsTransactionPeerKind.AppStore);
        StoreTransactionHelper.PeerKindFor("playmarket").ShouldBe(StarsTransactionPeerKind.PlayMarket);
        StoreTransactionHelper.PeerKindFor("stripe").ShouldBe(StarsTransactionPeerKind.PremiumBot);
    }

    [RequiresMongoDbFact]
    public async Task Unverifiable_card_charge_without_stripe_key_is_always_refused()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var checkout = new PremiumCardCheckout(
            mongo.Database,
            Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions()),
            NullLogger<PremiumCardCheckout>.Instance,
            Mock.Of<MyTelegram.Messenger.Services.TwoFactor.ITwoFactorService>());

        var form = await checkout.CreateAsync(UserId, 29900, "RUB", "Telegram Premium (1 month)", doc =>
        {
            doc.PremiumKind = PremiumCardCheckout.KindSubscription;
            doc.PremiumMonths = 1;
        });

        var intent = await checkout.FindAsync(form.FormId, UserId);

        var exception = await Should.ThrowAsync<RpcException>(() => checkout.ChargeAsync(intent, credentials: null));

        exception.RpcError.Message.ShouldBe("PAYMENT_PROVIDER_INVALID");
        (await mongo.Database.GetCollection<StripePaymentIntentDocument>(PremiumCardCheckout.CollectionName)
            .CountDocumentsAsync(x => x.FormId == form.FormId)).ShouldBe(1);
    }

    [Fact]
    public async Task Unverifiable_store_premium_purchase_is_always_refused()
    {
        var gate = new Mock<IPremiumPurchaseGate>();
        var pricing = new Mock<IPurchasePricing>();
        var service = new PremiumStorePurchaseService(
            Microsoft.Extensions.Options.Options.Create(new PremiumOptions()),
            Mock.Of<IPeerHelper>(),
            Mock.Of<IQueryProcessor>(),
            gate.Object,
            pricing.Object);

        var input = new RequestInput(
            "conn",
            ConnectionType.Generic,
            Guid.NewGuid(),
            0u,
            1,
            1,
            UserId: UserId,
            AuthKeyId: 1,
            PermAuthKeyId: 1,
            Layer: 222,
            Date: DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            DeviceType.Android,
            "127.0.0.1",
            SessionId: 0,
            AccessHashKeyId: 0);

        var exception = await Should.ThrowAsync<RpcException>(() =>
            service.SettleAsync(input, "appstore", new byte[] { 1, 2, 3 }, new TInputStorePaymentPremiumSubscription(), null));

        exception.RpcError.Message.ShouldBe("PAYMENT_PROVIDER_INVALID");
    }
}
