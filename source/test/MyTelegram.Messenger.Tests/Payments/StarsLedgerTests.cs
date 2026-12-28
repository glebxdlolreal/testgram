using EventFlow.Queries;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.PaidMedia;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.TwoFactor;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Payments;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Services.Extensions;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Payments;

/// <summary>
/// Feature: the Telegram Stars ledger behind <c>payments.getStarsStatus</c>,
/// <c>payments.getStarsTransactions</c>, <c>payments.getStarsTransactionsByID</c>,
/// <c>payments.refundStarsCharge</c>, revenue withdrawal and business-bot transfers.
/// See https://corefork.telegram.org/api/stars
/// </summary>
public class StarsLedgerTests
{
    private const long UserId = 2_010_001;
    private const long BotId = 600_000_000_001;
    private const long ChannelId = 1_000_000_001;
    private const long OtherUserId = 2_010_002;

    private static IRequestInput Input(long userId = UserId)
    {
        var input = new Mock<IRequestInput>(MockBehavior.Loose);
        input.SetupGet(x => x.UserId).Returns(userId);
        return input.Object;
    }

    private static IUserConverterService Users()
    {
        var users = new Mock<IUserConverterService>(MockBehavior.Loose);
        users.Setup(u => u.GetUserListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(),
                It.IsAny<bool>(), It.IsAny<bool>()))
            .ReturnsAsync([]);
        return users.Object;
    }

    private static IChatConverterService Chats()
    {
        var chats = new Mock<IChatConverterService>(MockBehavior.Loose);
        chats.Setup(c => c.GetChannelListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(),
                It.IsAny<IReadOnlyCollection<IChannelMemberReadModel>?>()))
            .ReturnsAsync([]);
        return chats.Object;
    }

    private static IObject Unwrap(IObject result) => result is TRpcResult rpcResult ? rpcResult.Result : result;

    private static Mock<IQueryProcessor> Queries(long channelCreatorId = UserId, bool botIsBot = true)
    {
        var queries = new Mock<IQueryProcessor>(MockBehavior.Loose);
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetUserByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GetUserByIdQuery query, CancellationToken _) =>
            {
                var user = new Mock<IUserReadModel>();
                user.SetupGet(u => u.UserId).Returns(query.UserId);
                user.SetupGet(u => u.Bot).Returns(query.UserId == BotId && botIsBot);
                return user.Object;
            });
        var channel = new Mock<IChannelReadModel>();
        channel.SetupGet(c => c.ChannelId).Returns(ChannelId);
        channel.SetupGet(c => c.CreatorId).Returns(channelCreatorId);
        channel.SetupGet(c => c.AdminList).Returns([]);
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetChannelByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channel.Object);
        return queries;
    }

    private static GetStarsTransactionsHandler TransactionsHandler(IMongoDatabase db, Mock<IQueryProcessor>? queries = null) =>
        new(db, new PeerHelper(), (queries ?? Queries()).Object,
            Users(),
            Chats(),
            new MyTelegram.Messenger.Services.StarsSubscriptions.StarsSubscriptionService(db, Mock.Of<IObjectMessageSender>(), Mock.Of<IBotUpdatesSender>()));

    private static async Task SeedAsync(IMongoDatabase db, long userId, int count, int date)
    {
        for (var i = 0; i < count; i++)
        {
            await StarsBalanceHelper.AddTransactionAsync(db, userId, i + 1, title: $"row {i}");
        }

        // Every row in the same second: the case paging by date alone cannot order.
        await db.GetCollection<StarsTransactionDocument>("star-transactions")
            .UpdateManyAsync(x => x.UserId == userId, Builders<StarsTransactionDocument>.Update.Set(x => x.Date, date));
    }

    private static async Task<List<string>> ReadAllPagesAsync(IMongoDatabase db, bool ascending, int limit)
    {
        var handler = TransactionsHandler(db);
        var ids = new List<string>();
        string offset = string.Empty;
        for (var page = 0; page < 50; page++)
        {
            var status = (TStarsStatus)Unwrap(await handler.HandleAsync(Input(), new Schema.Payments.RequestGetStarsTransactions
            {
                Peer = new TInputPeerSelf(),
                Offset = offset,
                Limit = limit,
                Ascending = ascending
            }));
            ids.AddRange(status.History.Cast<TStarsTransaction>().Select(t => t.Id));
            if (status.NextOffset == null)
            {
                return ids;
            }

            offset = status.NextOffset;
        }

        throw new InvalidOperationException("pagination never ended");
    }

    [RequiresMongoDbFact]
    public async Task Paging_returns_every_transaction_exactly_once_in_both_directions()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await SeedAsync(mongo.Database, UserId, 23, 1_700_000_000);

        var descending = await ReadAllPagesAsync(mongo.Database, ascending: false, limit: 5);
        var ascending = await ReadAllPagesAsync(mongo.Database, ascending: true, limit: 5);

        descending.Count.ShouldBe(23);
        descending.Distinct().Count().ShouldBe(23);
        ascending.ShouldBe(Enumerable.Reverse(descending).ToList());
    }

    [RequiresMongoDbFact]
    public async Task The_last_page_carries_no_next_offset()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await SeedAsync(mongo.Database, UserId, 5, 1_700_000_000);

        var status = (TStarsStatus)Unwrap(await TransactionsHandler(mongo.Database).HandleAsync(Input(),
            new Schema.Payments.RequestGetStarsTransactions { Peer = new TInputPeerSelf(), Offset = string.Empty, Limit = 5 }));

        status.History.Count.ShouldBe(5);
        status.NextOffset.ShouldBeNull();
    }

    [RequiresMongoDbFact]
    public async Task A_channel_ledger_is_closed_to_non_admins()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await ChannelRevenueHelper.CreditAsync(mongo.Database, ChannelId, ChannelRevenueHelper.StarsCurrency, 100, sourceUserId: OtherUserId);

        var exception = await Should.ThrowAsync<Exception>(() => TransactionsHandler(mongo.Database, Queries(channelCreatorId: OtherUserId))
            .HandleAsync(Input(), new Schema.Payments.RequestGetStarsTransactions
            {
                Peer = new TInputPeerChannel { ChannelId = ChannelId },
                Offset = string.Empty,
                Limit = 10
            }));

        exception.Message.ShouldContain("CHAT_ADMIN_REQUIRED");
    }

    [RequiresMongoDbFact]
    public async Task A_channel_admin_reads_the_channel_revenue_ledger()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await ChannelRevenueHelper.CreditAsync(mongo.Database, ChannelId, ChannelRevenueHelper.StarsCurrency, 100, sourceUserId: OtherUserId);

        var status = (TStarsStatus)Unwrap(await TransactionsHandler(mongo.Database).HandleAsync(Input(),
            new Schema.Payments.RequestGetStarsTransactions
            {
                Peer = new TInputPeerChannel { ChannelId = ChannelId },
                Offset = string.Empty,
                Limit = 10
            }));

        status.Balance.ShouldBeOfType<TStarsAmount>().Amount.ShouldBe(100);
        status.History.Count.ShouldBe(1);
    }

    [RequiresMongoDbFact]
    public async Task A_bot_ledger_is_the_bots_own_stars_wallet()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await mongo.Database.GetCollection<MongoDB.Bson.BsonDocument>("bot-owners").InsertOneAsync(
            new MongoDB.Bson.BsonDocument { { "BotId", BotId }, { "OwnerId", UserId } });
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, BotId, 70);
        await StarsBalanceHelper.AddTransactionAsync(mongo.Database, BotId, 70, peerUserId: OtherUserId);

        var status = (TStarsStatus)Unwrap(await TransactionsHandler(mongo.Database).HandleAsync(Input(),
            new Schema.Payments.RequestGetStarsTransactions
            {
                Peer = new TInputPeerUser { UserId = BotId },
                Offset = string.Empty,
                Limit = 10
            }));

        status.Balance.ShouldBeOfType<TStarsAmount>().Amount.ShouldBe(70);
        status.History.Count.ShouldBe(1);
    }

    [RequiresMongoDbFact]
    public async Task Concurrent_debits_never_drive_the_balance_negative()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, UserId, 10);

        var results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => StarsBalanceHelper.TryDebitAsync(mongo.Database, UserId, 3)));

        results.Count(x => x).ShouldBe(3);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserId)).ShouldBe(1);
    }

    private static RefundStarsChargeHandler RefundHandler(IMongoDatabase db) =>
        new(db, new PeerHelper(), Queries().Object,
            new Mock<IMessageAppService>(MockBehavior.Loose).Object,
            new Mock<IObjectMessageSender>(MockBehavior.Loose).Object,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RefundStarsChargeHandler>.Instance);

    private static async Task<string> SeedChargeAsync(IMongoDatabase db, long amount)
    {
        var chargeId = StarsBalanceHelper.NewTransactionId();
        await StarsBalanceHelper.AddTransactionAsync(db, OtherUserId, -amount, peerUserId: BotId, transactionId: chargeId);
        await StarsBalanceHelper.AddTransactionAsync(db, BotId, amount, peerUserId: OtherUserId, transactionId: chargeId);
        return chargeId;
    }

    [RequiresMongoDbFact]
    public async Task A_refund_reuses_the_charge_id_and_is_found_by_the_refund_flag()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, BotId, 50);
        var chargeId = await SeedChargeAsync(mongo.Database, 50);

        await RefundHandler(mongo.Database).HandleAsync(Input(BotId), new Schema.Payments.RequestRefundStarsCharge
        {
            UserId = new TInputUser { UserId = OtherUserId },
            ChargeId = chargeId
        });

        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, OtherUserId)).ShouldBe(50);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, BotId)).ShouldBe(0);

        var byId = new GetStarsTransactionsByIDHandler(mongo.Database, new PeerHelper(), Queries().Object,
            Users(), Chats());
        var status = (TStarsStatus)Unwrap(await byId.HandleAsync(Input(OtherUserId), new Schema.Payments.RequestGetStarsTransactionsByID
        {
            Peer = new TInputPeerSelf(),
            Id = [new TInputStarsTransaction { Id = chargeId, Refund = true }, new TInputStarsTransaction { Id = chargeId }]
        }));

        var history = status.History.Cast<TStarsTransaction>().ToList();
        history.Count.ShouldBe(2);
        history[0].Refund.ShouldBeTrue();
        history[0].Amount.ShouldBeOfType<TStarsAmount>().Amount.ShouldBe(50);
        history[1].Refund.ShouldBeFalse();
        history.ShouldAllBe(t => t.Id == chargeId);
    }

    [RequiresMongoDbFact]
    public async Task A_charge_is_refunded_only_once()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, BotId, 100);
        var chargeId = await SeedChargeAsync(mongo.Database, 50);
        var request = new Schema.Payments.RequestRefundStarsCharge { UserId = new TInputUser { UserId = OtherUserId }, ChargeId = chargeId };

        await RefundHandler(mongo.Database).HandleAsync(Input(BotId), request);
        var exception = await Should.ThrowAsync<Exception>(() => RefundHandler(mongo.Database).HandleAsync(Input(BotId), request));

        exception.Message.ShouldContain("CHARGE_");
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, OtherUserId)).ShouldBe(50);
    }

    [RequiresMongoDbFact]
    public async Task A_bot_cannot_refund_stars_it_no_longer_holds()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var chargeId = await SeedChargeAsync(mongo.Database, 50);

        var exception = await Should.ThrowAsync<Exception>(() => RefundHandler(mongo.Database).HandleAsync(Input(BotId),
            new Schema.Payments.RequestRefundStarsCharge { UserId = new TInputUser { UserId = OtherUserId }, ChargeId = chargeId }));

        exception.Message.ShouldContain("BALANCE_TOO_LOW");
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, BotId)).ShouldBe(0);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, OtherUserId)).ShouldBe(0);

        // The charge stays refundable once the bot has the stars again.
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, BotId, 50);
        await RefundHandler(mongo.Database).HandleAsync(Input(BotId),
            new Schema.Payments.RequestRefundStarsCharge { UserId = new TInputUser { UserId = OtherUserId }, ChargeId = chargeId });
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, OtherUserId)).ShouldBe(50);
    }

    private static GetStarsRevenueWithdrawalUrlHandler WithdrawalHandler(IMongoDatabase db, bool hasPassword, bool srpValid = true)
    {
        var twoFactor = new Mock<ITwoFactorService>(MockBehavior.Loose);
        twoFactor.Setup(t => t.GetPasswordAsync(UserId)).ReturnsAsync(hasPassword ? new UserPasswordDocument() : null);
        twoFactor.Setup(t => t.GetUserIdBySrpIdAsync(It.IsAny<long>())).ReturnsAsync(UserId);
        twoFactor.Setup(t => t.VerifySrpAsync(UserId, It.IsAny<long>(), It.IsAny<byte[]>(), It.IsAny<byte[]>())).ReturnsAsync(srpValid);
        return new GetStarsRevenueWithdrawalUrlHandler(db, new PeerHelper(), Queries().Object, twoFactor.Object,
            new Mock<IAppConfigHelper>(MockBehavior.Loose).Object,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<GetStarsRevenueWithdrawalUrlHandler>.Instance);
    }

    private static Schema.Payments.RequestGetStarsRevenueWithdrawalUrl WithdrawalRequest(IInputCheckPasswordSRP password) => new()
    {
        Peer = new TInputPeerChannel { ChannelId = ChannelId },
        Password = password
    };

    private static TInputCheckPasswordSRP Srp() => new() { SrpId = 1, A = new byte[] { 1 }, M1 = new byte[] { 2 } };

    [RequiresMongoDbFact]
    public async Task Withdrawal_without_2fa_is_PASSWORD_MISSING()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await ChannelRevenueHelper.CreditAsync(mongo.Database, ChannelId, ChannelRevenueHelper.StarsCurrency, 5_000);

        var exception = await Should.ThrowAsync<Exception>(() =>
            WithdrawalHandler(mongo.Database, hasPassword: false).HandleAsync(Input(), WithdrawalRequest(new TInputCheckPasswordEmpty())));

        exception.Message.ShouldContain("PASSWORD_MISSING");
    }

    [RequiresMongoDbFact]
    public async Task Withdrawal_with_2fa_but_no_proof_is_PASSWORD_HASH_INVALID()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await ChannelRevenueHelper.CreditAsync(mongo.Database, ChannelId, ChannelRevenueHelper.StarsCurrency, 5_000);

        var exception = await Should.ThrowAsync<Exception>(() =>
            WithdrawalHandler(mongo.Database, hasPassword: true).HandleAsync(Input(), WithdrawalRequest(new TInputCheckPasswordEmpty())));

        exception.Message.ShouldContain("PASSWORD_HASH_INVALID");
    }

    [RequiresMongoDbFact]
    public async Task A_valid_withdrawal_fails_honestly_and_moves_nothing()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await ChannelRevenueHelper.CreditAsync(mongo.Database, ChannelId, ChannelRevenueHelper.StarsCurrency, 5_000);

        var exception = await Should.ThrowAsync<Exception>(() =>
            WithdrawalHandler(mongo.Database, hasPassword: true).HandleAsync(Input(), WithdrawalRequest(Srp())));

        exception.Message.ShouldContain("UNSUPPORTED");
        (await ChannelRevenueHelper.GetBalanceAsync(mongo.Database, ChannelId, ChannelRevenueHelper.StarsCurrency)).Current.ShouldBe(5_000);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserId)).ShouldBe(0);
    }

    [RequiresMongoDbFact]
    public async Task Withdrawal_below_the_minimum_is_BALANCE_TOO_LOW()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await ChannelRevenueHelper.CreditAsync(mongo.Database, ChannelId, ChannelRevenueHelper.StarsCurrency, 999);

        var exception = await Should.ThrowAsync<Exception>(() =>
            WithdrawalHandler(mongo.Database, hasPassword: true).HandleAsync(Input(), WithdrawalRequest(Srp())));

        exception.Message.ShouldContain("BALANCE_TOO_LOW");
    }

    [RequiresMongoDbFact]
    public async Task A_business_account_transfers_stars_to_its_connected_bot()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, UserId, 30);
        var sender = new Mock<IObjectMessageSender>(MockBehavior.Loose).Object;

        using (BusinessConnectionScope.Enter(BotId))
        {
            Task<long> Issue() => PaidMediaPaymentForms.IssueAsync(mongo.Database, UserId,
                PaidMediaPaymentForms.BusinessTransfer(BotId), 20);
            Task Pay(long formId, long stars = 20) => BusinessBotStarsTransfer.TransferAsync(mongo.Database, sender,
                Input(), new TInputInvoiceBusinessBotTransferStars { Bot = new TInputUserSelf(), Stars = stars }, formId);
            var first = await Issue();
            (await Should.ThrowAsync<Exception>(() => Pay(first, 21))).Message.ShouldContain("STARS_FORM_AMOUNT_MISMATCH");
            await Pay(first);
            (await Should.ThrowAsync<Exception>(() => Pay(first))).Message.ShouldContain("FORM_SUBMIT_DUPLICATE");
            var second = await Issue();
            (await Should.ThrowAsync<Exception>(() => Pay(second))).Message.ShouldContain("BALANCE_TOO_LOW");
        }

        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserId)).ShouldBe(10);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, BotId)).ShouldBe(20);
        var rows = await mongo.Database.GetCollection<StarsTransactionDocument>("star-transactions").Find(_ => true).ToListAsync();
        rows.Count.ShouldBe(2);
        rows.ShouldAllBe(r => r.BusinessTransfer && r.TransactionId == rows[0].TransactionId);
    }

    [Fact]
    public async Task A_business_transfer_outside_a_business_connection_is_BOT_INVALID()
    {
        var exception = await Should.ThrowAsync<Exception>(() => BusinessBotStarsTransfer.TransferAsync(
            new Mock<IMongoDatabase>().Object, new Mock<IObjectMessageSender>().Object, Input(),
            new TInputInvoiceBusinessBotTransferStars { Bot = new TInputUserSelf(), Stars = 5 }, 1));

        exception.Message.ShouldContain("BOT_INVALID");
    }

    [Fact]
    public void Top_ups_name_the_store_they_were_bought_through()
    {
        StarsBalanceHelper.BuildPeer(null, null, StarsTransactionPeerKind.PremiumBot).ShouldBeOfType<TStarsTransactionPeerPremiumBot>();
        StarsBalanceHelper.BuildPeer(null, null, StarsTransactionPeerKind.AppStore).ShouldBeOfType<TStarsTransactionPeerAppStore>();
        StarsBalanceHelper.BuildPeer(null, null, null).ShouldBeOfType<TStarsTransactionPeerUnsupported>();
    }

    [Fact]
    public void Transaction_without_bot_payload_leaves_flag_unset()
    {
        // A null payload must stay null: `cond ? new ReadOnlyMemory<byte>(x) : null` silently turns the null
        // literal into an empty ReadOnlyMemory and sets flags.7, showing every buyer an empty bot_payload.
        StarsBalanceHelper.ToTl(new StarsTransactionDocument { Id = "a", TransactionId = "a", UserId = UserId, Amount = -1 })
            .BotPayload.ShouldBeNull();
        StarsBalanceHelper.BsonToTl(new BsonDocument { { "_id", "a" }, { "BotPayload", BsonNull.Value } })
            .BotPayload.ShouldBeNull();

        StarsBalanceHelper.ToTl(new StarsTransactionDocument { Id = "b", TransactionId = "b", UserId = BotId, Amount = 1, BotPayload = [1, 2] })
            .BotPayload!.Value.ToArray().ShouldBe(new byte[] { 1, 2 });
        StarsBalanceHelper.BsonToTl(new BsonDocument { { "_id", "b" }, { "BotPayload", new BsonBinaryData(new byte[] { 3 }) } })
            .BotPayload!.Value.ToArray().ShouldBe(new byte[] { 3 });
    }
}
