using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Core;
using MyTelegram.Domain.Shared;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.PaidMessages;
using MyTelegram.Messenger.Services.Privacy;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Services.Services;
using Shouldly;

namespace MyTelegram.Messenger.Tests.ActionBar;

/// <summary>
/// Verifies <see cref="PaidMessagesPolicyService"/> pricing, exemptions, and enforcement.
/// </summary>
public class PaidMessagesPolicyTests
{
    private const long SenderId = 2_010_010;
    private const long RecipientId = 2_010_020;

    private sealed class Harness
    {
        public Mock<IPrivacyAppService> PrivacyApp { get; } = new(MockBehavior.Loose);
        public Mock<IContactAppService> ContactApp { get; } = new(MockBehavior.Loose);
        public Mock<IUserAppService> UserApp { get; } = new(MockBehavior.Loose);
        public Mock<IObjectMessageSender> Sender { get; } = new(MockBehavior.Loose);
        public List<BsonDocument> Exceptions { get; } = [];
        public List<BsonDocument> Messages { get; } = [];
        public List<PrivacyDocument> PrivacyDocs { get; } = [];

        public Harness(long? recipientStars = 50)
        {
            var senderUser = new Mock<IUserReadModel>(MockBehavior.Loose);
            senderUser.SetupGet(u => u.UserId).Returns(SenderId);
            var recipientUser = new Mock<IUserReadModel>(MockBehavior.Loose);
            recipientUser.SetupGet(u => u.UserId).Returns(RecipientId);
            UserApp.Setup(u => u.GetAsync(SenderId)).ReturnsAsync(senderUser.Object);
            UserApp.Setup(u => u.GetAsync(RecipientId)).ReturnsAsync(recipientUser.Object);

            if (recipientStars.HasValue)
            {
                PrivacyApp.Setup(p => p.GetGlobalPrivacySettingsAsync(RecipientId))
                    .ReturnsAsync(new GlobalPrivacySettingsCacheItem(false, false, false, false, false, recipientStars.Value));
            }

            ContactApp.Setup(c => c.GetContactTypeAsync(RecipientId, SenderId)).ReturnsAsync(ContactType.None);
        }

        public PaidMessagesPolicyService Build()
        {
            var excCol = PeerSettingsServiceTests.CreateInMemoryBsonCollection(Exceptions);
            var msgCol = PeerSettingsServiceTests.CreateInMemoryBsonCollection(Messages);
            var privCol = new Mock<IMongoCollection<PrivacyDocument>>(MockBehavior.Loose);
            privCol.Setup(c => c.FindAsync(
                    It.IsAny<FilterDefinition<PrivacyDocument>>(),
                    It.IsAny<FindOptions<PrivacyDocument, BsonDocument>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => PeerSettingsServiceTests.CreateCursor(
                    PrivacyDocs.Select(p => new BsonDocument { ["_id"] = p.Id }).ToList()));

            var db = new Mock<IMongoDatabase>(MockBehavior.Loose);
            db.Setup(d => d.GetCollection<BsonDocument>("paid_messages_exceptions", It.IsAny<MongoCollectionSettings>()))
                .Returns(excCol.Object);
            db.Setup(d => d.GetCollection<BsonDocument>("eventflow-messagereadmodel", It.IsAny<MongoCollectionSettings>()))
                .Returns(msgCol.Object);
            db.Setup(d => d.GetCollection<PrivacyDocument>("privacy-readmodel", It.IsAny<MongoCollectionSettings>()))
                .Returns(privCol.Object);

            return new PaidMessagesPolicyService(
                PrivacyApp.Object,
                ContactApp.Object,
                UserApp.Object,
                db.Object,
                Sender.Object);
        }
    }

    [Fact]
    public async Task ReturnsNull_WhenRecipientDoesNotCharge()
    {
        var h = new Harness(recipientStars: 0);
        (await h.Build().GetRequiredStarsToSendAsync(SenderId, RecipientId)).ShouldBeNull();
    }

    [Fact]
    public async Task ReturnsPrice_ForUnexemptedStranger()
    {
        var h = new Harness(recipientStars: 50);
        (await h.Build().GetRequiredStarsToSendAsync(SenderId, RecipientId)).ShouldBe(50L);
    }

    [Theory]
    [InlineData(ContactType.Mutual)]
    [InlineData(ContactType.TargetUserIsMyContact)]
    public async Task ReturnsZero_WhenSenderIsInRecipientsContacts(ContactType contactType)
    {
        var h = new Harness(recipientStars: 50);
        h.ContactApp.Setup(c => c.GetContactTypeAsync(RecipientId, SenderId)).ReturnsAsync(contactType);

        (await h.Build().GetRequiredStarsToSendAsync(SenderId, RecipientId)).ShouldBe(0L);
    }

    [Fact]
    public async Task ReturnsZero_WhenExplicitExceptionExists()
    {
        var h = new Harness(recipientStars: 50);
        h.Exceptions.Add(new BsonDocument { ["_id"] = $"exception-{RecipientId}-{SenderId}" });

        (await h.Build().GetRequiredStarsToSendAsync(SenderId, RecipientId)).ShouldBe(0L);
    }

    [Fact]
    public async Task ReturnsZero_WhenRecipientMessagedSenderFirst()
    {
        var h = new Harness(recipientStars: 50);
        h.Messages.Add(new BsonDocument
        {
            ["_id"] = "m1",
            ["OwnerPeerId"] = RecipientId,
            ["ToPeerId"] = SenderId,
            ["ToPeerType"] = (int)PeerType.User,
            ["Out"] = true
        });

        (await h.Build().GetRequiredStarsToSendAsync(SenderId, RecipientId)).ShouldBe(0L);
    }

    [Fact]
    public async Task ReturnsZero_WhenPrivacyKeyNoPaidMessagesExplicitlyAllowsSender()
    {
        var h = new Harness(recipientStars: 50);
        h.PrivacyDocs.Add(new PrivacyDocument { Id = "p1", UserId = RecipientId, PrivacyType = PrivacyType.NoPaidMessages });
        // ApplyPrivacyAsync does NOT invoke onNotAllowed -> sender is allowed!
        h.PrivacyApp.Setup(p => p.ApplyPrivacyAsync(SenderId, RecipientId, It.IsAny<Action<PrivacyValueType>>(), It.IsAny<List<PrivacyType>>()))
            .Returns(Task.CompletedTask);

        (await h.Build().GetRequiredStarsToSendAsync(SenderId, RecipientId)).ShouldBe(0L);
    }

    [RequiresMongoDbFact]
    public async Task PaidAlbum_ChargesEveryItemAndReturnsTheUnitPrice()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        var h = new Harness(recipientStars: 10);
        var policy = new PaidMessagesPolicyService(h.PrivacyApp.Object, h.ContactApp.Object, h.UserApp.Object,
            db, h.Sender.Object);
        await StarsBalanceHelper.AddBalanceAsync(db, SenderId, 20);

        var limitError = await Should.ThrowAsync<RpcException>(() =>
            policy.EnforceAndChargePrivateMessageAsync(SenderId, RecipientId, allowPaidStars: 10, messageCount: 3));
        limitError.RpcError.Message.ShouldBe("ALLOW_PAYMENT_REQUIRED_10");
        var balanceError = await Should.ThrowAsync<RpcException>(() =>
            policy.EnforceAndChargePrivateMessageAsync(SenderId, RecipientId, allowPaidStars: 30, messageCount: 3));
        balanceError.RpcError.Message.ShouldBe("BALANCE_TOO_LOW");
        (await StarsBalanceHelper.GetBalanceAsync(db, SenderId)).ShouldBe(20L);
        (await StarsBalanceHelper.GetBalanceAsync(db, RecipientId)).ShouldBe(0L);

        await StarsBalanceHelper.AddBalanceAsync(db, SenderId, 10);
        var price = await policy.EnforceAndChargePrivateMessageAsync(SenderId, RecipientId, allowPaidStars: 30, messageCount: 3);
        price.ShouldBe(10L);
        (await StarsBalanceHelper.GetBalanceAsync(db, SenderId)).ShouldBe(0L);
        (await StarsBalanceHelper.GetBalanceAsync(db, RecipientId)).ShouldBe(30L);

        var entries = await db.GetCollection<BsonDocument>("star-transactions").Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
        entries.Count.ShouldBe(2);
        entries.ShouldAllBe(e => e["PaidMessages"].AsInt32 == 3);
        entries.Select(e => e["TransactionId"].AsString).Distinct().Count().ShouldBe(1);
        entries.Single(e => e["UserId"].AsInt64 == SenderId)["Amount"].AsInt64.ShouldBe(-30L);
        entries.Single(e => e["UserId"].AsInt64 == RecipientId)["Amount"].AsInt64.ShouldBe(30L);
    }

    [Fact]
    public async Task EnforceAndCharge_ThrowsAllowPaymentRequired_WhenAllowPaidStarsTooLow()
    {
        var h = new Harness(recipientStars: 50);
        var ex = await Should.ThrowAsync<RpcException>(() =>
            h.Build().EnforceAndChargePrivateMessageAsync(SenderId, RecipientId, allowPaidStars: 10));

        ex.RpcError.ErrorCode.ShouldBe(403);
        ex.RpcError.Message.ShouldBe("ALLOW_PAYMENT_REQUIRED_50");
    }

    [Fact]
    public async Task EnforceAndCharge_ReturnsNullWithoutCharging_WhenExempted()
    {
        var h = new Harness(recipientStars: 50);
        h.Exceptions.Add(new BsonDocument { ["_id"] = $"exception-{RecipientId}-{SenderId}" });

        var charged = await h.Build().EnforceAndChargePrivateMessageAsync(SenderId, RecipientId, allowPaidStars: null);
        charged.ShouldBeNull();
    }
}
