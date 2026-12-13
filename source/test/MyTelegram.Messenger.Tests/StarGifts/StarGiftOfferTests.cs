using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Moq;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.PaidMessages;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Schema;
using MyTelegram.Schema.Payments;
using MyTelegram.Services.Services;
using Shouldly;

namespace MyTelegram.Messenger.Tests.StarGifts;

public class StarGiftOfferTests
{
    [RequiresMongoDbTheory]
    [InlineData(null, null)]
    [InlineData(0L, null)]
    [InlineData(0L, 50L)]
    [InlineData(50L, null)]
    [InlineData(50L, 49L)]
    [InlineData(50L, 50L)]
    public async Task Offer_charges_only_the_sender_specific_message_price(long? requiredStars, long? allowedStars)
    {
        const long buyer = 2010010, owner = 2010020;
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        await db.GetCollection<UniqueStarGiftDocument>("unique-star-gifts").InsertOneAsync(new()
        {
            Slug = "Cake-1", OwnerUserId = owner, OfferMinStars = 100
        });
        await StarsBalanceHelper.AddBalanceAsync(db, buyer, 500);
        var input = Mock.Of<IRequestInput>(i => i.UserId == buyer);
        var request = new RequestSendStarGiftOffer
        {
            Peer = new TInputPeerUser { UserId = owner }, Slug = "Cake-1", RandomId = 42,
            Duration = 21600, Price = new TStarsAmount { Amount = 200 }, AllowPaidStars = allowedStars
        };
        var peers = new Mock<IPeerHelper>();
        peers.Setup(p => p.GetPeer(request.Peer, buyer)).Returns(new Peer(PeerType.User, owner));
        var policy = new Mock<IPaidMessagesPolicyService>(MockBehavior.Strict);
        policy.Setup(p => p.GetRequiredStarsToSendAsync(buyer, owner)).ReturnsAsync(requiredStars);
        var service = new StarGiftOfferService(db, peers.Object, policy.Object, Mock.Of<IMessageAppService>(),
            Mock.Of<IObjectMessageSender>(), Mock.Of<IStarGiftCollectibleService>(), Mock.Of<IStarGiftMessageService>(),
            NullLogger<StarGiftOfferService>.Instance);
        var offers = db.GetCollection<StarGiftOfferDocument>("star-gift-offers");
        var fee = requiredStars ?? 0;
        if ((allowedStars ?? 0) < fee)
        {
            var error = await Should.ThrowAsync<RpcException>(() => service.SendAsync(input, request));
            error.RpcError.Message.ShouldBe("ALLOW_PAYMENT_REQUIRED_50");
            (await StarsBalanceHelper.GetBalanceAsync(db, buyer)).ShouldBe(500);
            (await offers.Find(_ => true).AnyAsync()).ShouldBeFalse();
        }
        else
        {
            await service.SendAsync(input, request);
            (await StarsBalanceHelper.GetBalanceAsync(db, buyer)).ShouldBe(300 - fee);
            (await offers.Find(_ => true).SingleAsync()).PaidMessageStars.ShouldBe(fee);
        }
        policy.VerifyAll();
    }
}
