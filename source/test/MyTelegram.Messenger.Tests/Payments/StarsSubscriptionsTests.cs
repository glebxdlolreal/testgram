using EventFlow;
using EventFlow.Aggregates;
using EventFlow.Queries;
using EventFlow.ReadStores;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Tests.SecretChat;
using MyTelegram.Core;
using MyTelegram.Domain;
using MyTelegram.Domain.Aggregates.Channel;
using MyTelegram.Domain.Aggregates.ChatInvite;
using MyTelegram.Domain.Extensions;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Help;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Localization;
using MyTelegram.Messenger.Services.PaidMedia;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.StarsSubscriptions;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Impl;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Extensions;
using MyTelegram.Schema.Payments;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Payments;

/// <summary>
/// Feature: Telegram Star subscriptions to channels (paid invite links) and bots (subscription invoices).
/// See https://corefork.telegram.org/api/subscriptions
/// </summary>
public class StarsSubscriptionsTests
{
    private const long UserId = 2_020_001;
    private const long OtherUserId = 2_020_002;
    private const long BotId = 600_000_000_021;
    private const long ChannelId = 1_000_000_021;
    private const int Month = ChatInviteSubscriptionPricing.MonthlyPeriod;

    private static int Now => DateTime.UtcNow.ToTimestamp();

    private static IRequestInput Input(long userId = UserId)
    {
        var input = new Mock<IRequestInput>(MockBehavior.Loose);
        input.SetupGet(x => x.UserId).Returns(userId);
        input.SetupGet(x => x.ReqMsgId).Returns(777);
        return input.Object;
    }

    private static IObject Unwrap(IObject result) => result is TRpcResult rpcResult ? rpcResult.Result : result;

    private static StarsSubscriptionService Service(IMongoDatabase db) => new(db, Mock.Of<IObjectMessageSender>(), Mock.Of<IBotUpdatesSender>());

    private static IMongoCollection<StarsSubscriptionDocument> Collection(IMongoDatabase db) =>
        db.GetCollection<StarsSubscriptionDocument>(StarsSubscriptionService.CollectionName);

    private static Task InsertAsync(IMongoDatabase db, StarsSubscriptionDocument document) =>
        Collection(db).InsertOneAsync(document);

    private static StarsSubscriptionDocument ChannelSubscription(int untilDate, bool canceled = false, long amount = 10,
        long userId = UserId) => new()
    {
        Id = StarsSubscriptionService.BuildId(userId, ChannelId),
        UserId = userId,
        PeerId = ChannelId,
        InviteHash = "paidlink",
        Period = Month,
        Amount = amount,
        UntilDate = untilDate,
        Canceled = canceled,
        Date = untilDate - Month
    };

    private static StarsSubscriptionDocument BotSubscription(string chargeId, int untilDate, long amount = 7) => new()
    {
        Id = StarsSubscriptionService.BuildBotId(UserId, BotId, chargeId),
        UserId = UserId,
        PeerId = BotId,
        Bot = true,
        ChargeId = chargeId,
        InvoiceSlug = "slug-" + chargeId,
        InvoicePayload = "gold"u8.ToArray(),
        Title = "Gold plan",
        Period = Month,
        Amount = amount,
        UntilDate = untilDate,
        Date = untilDate - Month
    };

    private static Mock<IQueryProcessor> Queries(IChannelMemberReadModel? member = null, long creatorId = OtherUserId)
    {
        var queries = new Mock<IQueryProcessor>(MockBehavior.Loose);
        var channel = new Mock<IChannelReadModel>();
        channel.SetupGet(c => c.ChannelId).Returns(ChannelId);
        channel.SetupGet(c => c.Title).Returns("Paid channel");
        channel.SetupGet(c => c.CreatorId).Returns(creatorId);
        channel.SetupGet(c => c.AdminList).Returns([]);
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetChannelByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channel.Object);
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetChannelMemberByUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(member);
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetChannelMemberListByChannelIdListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(member == null ? [] : [member]);
        return queries;
    }

    private static IChannelMemberReadModel Member(bool left)
    {
        var member = new Mock<IChannelMemberReadModel>();
        member.SetupGet(m => m.ChannelId).Returns(ChannelId);
        member.SetupGet(m => m.UserId).Returns(UserId);
        member.SetupGet(m => m.Left).Returns(left);
        return member.Object;
    }

    private static async Task<string> ErrorOf(Func<Task> action)
    {
        var exception = await Should.ThrowAsync<Exception>(action);
        return exception.Message;
    }

    // ---- storage -----------------------------------------------------------------------------------

    [RequiresMongoDbFact]
    public async Task Every_paid_subscription_invoice_starts_its_own_bot_subscription()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var service = Service(mongo.Database);

        var first = await service.RecordBotSubscriptionAsync(UserId, BotId, "c1", Month, 50, "Gold", null, "slug", "gold"u8.ToArray());
        var second = await service.RecordBotSubscriptionAsync(UserId, BotId, "c2", Month, 50, "Gold", null, "slug", "gold"u8.ToArray());

        first.Id.ShouldNotBe(second.Id);
        (await service.GetSubscriptionsAsync(UserId)).Count.ShouldBe(2);
        (await service.GetBotSubscriptionByChargeAsync(BotId, UserId, "c2"))!.Id.ShouldBe(second.Id);
        first.UntilDate.ShouldBeInRange(Now + Month - 5, Now + Month + 5);
    }

    [RequiresMongoDbFact]
    public async Task A_bot_cancel_turns_renewal_off_and_restore_only_lifts_the_veto()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var service = Service(mongo.Database);
        var subscription = BotSubscription("c1", Now + 1000);
        await InsertAsync(mongo.Database, subscription);

        await service.SetBotCanceledAsync(subscription.Id, true);
        var canceled = await service.GetByIdAsync(subscription.Id);
        canceled!.BotCanceled.ShouldBeTrue();
        canceled.Canceled.ShouldBeTrue();

        await service.SetBotCanceledAsync(subscription.Id, false);
        var restored = await service.GetByIdAsync(subscription.Id);
        restored!.BotCanceled.ShouldBeFalse();
        restored.Canceled.ShouldBeTrue();
    }

    [RequiresMongoDbFact]
    public async Task Renewable_includes_bots_and_skips_cancelled_and_long_lapsed()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var now = Now;
        await InsertAsync(mongo.Database, BotSubscription("due", now - 10));
        await InsertAsync(mongo.Database, BotSubscription("ancient", now - StarsSubscriptionService.RenewalRetryWindow - 100));
        var canceled = BotSubscription("off", now - 10);
        canceled.Canceled = true;
        await InsertAsync(mongo.Database, canceled);
        await InsertAsync(mongo.Database, ChannelSubscription(now + 100));

        var renewable = await Service(mongo.Database).GetRenewableAsync(now - StarsSubscriptionService.RenewalRetryWindow, now + 200, 10);

        renewable.Select(p => p.ChargeId ?? "channel").OrderBy(p => p).ShouldBe(["channel", "due"]);
    }

    [Fact]
    public void Shortfall_takes_due_subscriptions_in_renewal_order_until_the_balance_runs_out()
    {
        var now = 1_800_000_000;
        var soon = ChannelSubscription(now + 3600, amount: 10);
        var later = BotSubscription("b", now + 7200, amount: 20);
        var far = BotSubscription("far", now + StarsSubscriptionService.ExpiringLeadTime + 10, amount: 100);
        var off = BotSubscription("off", now + 100, amount: 100);
        off.Canceled = true;

        var shortfall = StarsSubscriptionService.GetShortfall([soon, later, far, off], balance: 15, now);

        shortfall.Ids.ShouldBe([later.Id]);
        shortfall.MissingAmount.ShouldBe(15);
        StarsSubscriptionService.GetShortfall([soon, later], balance: 30, now).Ids.ShouldBeEmpty();
    }

    [RequiresMongoDbFact]
    public async Task Bot_gets_the_original_invoice_payload_once_per_change_and_failed_period()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var sender = new RecordingObjectMessageSender();
        var counter = new Mock<IBotQtsCounter>();
        var qts = 0;
        counter.Setup(x => x.NextAsync(BotId)).ReturnsAsync(() => ++qts);
        var botUpdates = new BotUpdatesSender(sender, mongo.Database, Mock.Of<IPtsHelper>(), Mock.Of<IIdGenerator>(),
            UpdateTestBus.Create(), counter.Object, NullLogger<BotUpdatesSender>.Instance);
        var service = new StarsSubscriptionService(mongo.Database, sender, botUpdates);
        var payload = "план:⭐/42"u8.ToArray();
        var plan = await service.RecordBotSubscriptionAsync(UserId, BotId, "c1", Month, 7, "Gold", null, null, payload);
        var handler = new ChangeStarsSubscriptionHandler(service);
        Task Change(bool cancel) => handler.HandleAsync(Input(), new RequestChangeStarsSubscription
        {
            Peer = new TInputPeerSelf(), SubscriptionId = plan.Id, Canceled = cancel
        });
        await Task.WhenAll(Change(true), Change(true));
        await Change(false);
        await Change(false);
        await service.ExtendAsync(plan.Id, Now - 5);
        var worker = RenewalWorker(mongo.Database, service: service);
        await worker.Service.ProcessDueSubscriptionsAsync();
        var due = (await service.GetByIdAsync(plan.Id))!.UntilDate;
        await service.MarkRenewalFailureReportedAsync(plan.Id, due);
        await service.ExtendAsync(plan.Id, due + Month);
        await service.MarkRenewalFailureReportedAsync(plan.Id, due);
        await service.MarkRenewalFailureReportedAsync(plan.Id, due + Month);

        var channel = ChannelSubscription(Now);
        await InsertAsync(mongo.Database, channel);
        await service.SetCanceledAsync(UserId, channel.Id, true);
        await service.SetCanceledAsync(UserId, channel.Id, false);
        await service.MarkRenewalFailureReportedAsync(channel.Id, channel.UntilDate);
        var updates = sender.Pushed.Select((push, index) =>
        {
            push.Peer.PeerId.ShouldBe(BotId);
            var update = push.Data.ShouldBeOfType<TUpdates>().Updates.ShouldHaveSingleItem()
                .ShouldBeOfType<TUpdateBotStarsSubscription>();
            update.Qts.ShouldBe(index + 1);
            update.UserId.ShouldBe(UserId);
            update.Payload.ToArray().ShouldBe(payload);
            return update.CalculateFlags();
        }).ToArray();
        updates.ShouldBe(new[] { 1, 4, 2, 2 });
    }

    [RequiresMongoDbFact]
    public async Task Legacy_subscription_uses_the_bots_original_sale_even_if_the_invoice_link_is_gone()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var plan = BotSubscription("legacy", Now - 5);
        plan.InvoicePayload = null;
        await InsertAsync(mongo.Database, plan);
        var payload = "original"u8.ToArray();
        await StarsBalanceHelper.AddTransactionAsync(mongo.Database, BotId, 7, peerUserId: UserId,
            transactionId: plan.ChargeId, subscriptionId: plan.Id, botPayload: payload);
        var sender = new Mock<IBotUpdatesSender>();
        var service = new StarsSubscriptionService(mongo.Database, Mock.Of<IObjectMessageSender>(), sender.Object);
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, UserId, plan.Amount);
        var worker = RenewalWorker(mongo.Database, service: service);
        await worker.Service.ProcessDueSubscriptionsAsync();
        worker.Sent.ShouldHaveSingleItem().MessageAction.ShouldBeOfType<TMessageActionPaymentSentMe>()
            .Payload.ToArray().ShouldBe(payload);
        await service.SetCanceledAsync(UserId, plan.Id, true);
        sender.Verify(x => x.PushUpdateToBotAsync(BotId, It.Is<TUpdateBotStarsSubscription>(u =>
            u.Canceled && u.UserId == UserId && u.Payload.ToArray().SequenceEqual(payload)), null, null), Times.Once);
    }

    // ---- renewal worker ----------------------------------------------------------------------------

    private sealed record Worker(
        StarsSubscriptionRenewalService Service,
        List<SendMessageInput> Sent,
        Mock<ICommandBus> Bus);

    private static Worker RenewalWorker(IMongoDatabase db, IChannelMemberReadModel? member = null, long creatorId = OtherUserId,
        IStarsSubscriptionService? service = null)
    {
        var sent = new List<SendMessageInput>();
        var messages = new Mock<IMessageAppService>();
        messages.Setup(m => m.SendMessageAsync(It.IsAny<List<SendMessageInput>>()))
            .Callback<List<SendMessageInput>>(sent.AddRange)
            .Returns(Task.CompletedTask);
        var language = new Mock<IUserLanguageResolver>();
        language.Setup(l => l.GetLanguageAsync(It.IsAny<long>())).ReturnsAsync(ServerLanguage.Default);
        var ids = new Mock<IIdGenerator>();
        ids.Setup(i => i.NextIdAsync(It.IsAny<IdType>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);
        var bus = new Mock<ICommandBus>();
        var queries = Queries(member, creatorId);
        var subscriptions = service ?? Service(db);
        var botPayments = new BotInvoicePaymentService(db, new PeerHelper(), queries.Object, Mock.Of<IObjectMessageSender>(),
            messages.Object, bus.Object, ids.Object, subscriptions, NullLogger<BotInvoicePaymentService>.Instance);

        return new Worker(new StarsSubscriptionRenewalService(db, subscriptions, botPayments, messages.Object, language.Object,
            queries.Object, bus.Object, NullLogger<StarsSubscriptionRenewalService>.Instance), sent, bus);
    }

    [RequiresMongoDbFact]
    public async Task A_due_bot_subscription_is_charged_and_the_bot_is_told_it_recurred()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var due = BotSubscription("c1", Now - 10, amount: 7);
        await InsertAsync(mongo.Database, due);
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, UserId, 10);
        var worker = RenewalWorker(mongo.Database);

        await worker.Service.ProcessDueSubscriptionsAsync();

        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserId)).ShouldBe(3);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, BotId)).ShouldBe(7);
        var renewed = await Service(mongo.Database).GetByIdAsync(due.Id);
        renewed!.UntilDate.ShouldBeGreaterThan(Now + Month - 20);

        var rows = await mongo.Database.GetCollection<StarsTransactionDocument>("star-transactions")
            .Find(x => x.SubscriptionId == due.Id).ToListAsync();
        rows.Count.ShouldBe(2);
        rows.ShouldAllBe(r => r.SubscriptionPeriod == Month);

        var message = worker.Sent.ShouldHaveSingleItem();
        message.ToPeer.PeerId.ShouldBe(BotId);
        var action = message.MessageAction.ShouldBeOfType<TMessageActionPaymentSentMe>();
        action.RecurringUsed.ShouldBeTrue();
        action.RecurringInit.ShouldBeFalse();
        action.SubscriptionUntilDate.ShouldBe(renewed.UntilDate);
        action.TotalAmount.ShouldBe(7);
    }

    [RequiresMongoDbFact]
    public async Task Concurrent_renewals_apply_the_current_threaded_fee_once()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var database = mongo.Database;
        var due = BotSubscription("threaded", Now - 5, amount: 10);
        await InsertAsync(database, due);
        await StarsBalanceHelper.AddBalanceAsync(database, UserId, 30);
        await database.GetCollection<BsonDocument>("botfather-bot-state").InsertOneAsync(
            new BsonDocument { { "BotUserId", BotId }, { "ForumView", true } });
        var first = RenewalWorker(database);
        var second = RenewalWorker(database);
        await Task.WhenAll(first.Service.ProcessDueSubscriptionsAsync(), second.Service.ProcessDueSubscriptionsAsync());

        (first.Sent.Count + second.Sent.Count).ShouldBe(1);
        (await StarsBalanceHelper.GetBalanceAsync(database, UserId)).ShouldBe(20);
        var balance = await StarsBalanceHelper.GetAmountAsync(database, BotId);
        (balance.Amount, balance.Nanos).ShouldBe((8L, 500000000));
        var sale = await database.GetCollection<StarsTransactionDocument>("star-transactions")
            .Find(row => row.UserId == BotId && row.SubscriptionId == due.Id).SingleAsync();
        sale.GrossStars.ShouldBe(10);
        (sale.Amount, sale.Nanos).ShouldBe((8L, 500000000));
    }

    [RequiresMongoDbFact]
    public async Task Already_claimed_and_unrecoverable_invoices_do_not_charge_or_report_a_failed_payment()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var db = mongo.Database;
        var claimed = BotSubscription("claimed", Now - 10);
        var missing = BotSubscription("missing", Now - 10);
        missing.InvoicePayload = null;
        await InsertAsync(db, claimed);
        await InsertAsync(db, missing);
        await db.GetCollection<BsonDocument>("bot-stars-charges").InsertOneAsync(
            new BsonDocument("_id", $"renew:{claimed.Id}:{claimed.UntilDate}"));
        await StarsBalanceHelper.AddBalanceAsync(db, UserId, 30);
        var sender = new Mock<IBotUpdatesSender>();
        var service = new StarsSubscriptionService(db, Mock.Of<IObjectMessageSender>(), sender.Object);
        var worker = RenewalWorker(db, service: service);

        await worker.Service.ProcessDueSubscriptionsAsync();

        worker.Sent.ShouldBeEmpty();
        sender.Verify(x => x.PushUpdateToBotAsync(It.IsAny<long>(), It.IsAny<IUpdate>(),
            It.IsAny<IList<IUser>?>(), It.IsAny<IList<IChat>?>()), Times.Never);
        (await StarsBalanceHelper.GetBalanceAsync(db, UserId)).ShouldBe(30);
        (await service.GetByIdAsync(claimed.Id))!.RenewalFailedUntilDate.ShouldBe(0);
        (await service.GetByIdAsync(missing.Id))!.RenewalFailedUntilDate.ShouldBe(0);
    }

    [RequiresMongoDbFact]
    public async Task A_bot_subscription_the_balance_cannot_cover_is_left_untouched()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var due = BotSubscription("c1", Now - 10, amount: 7);
        await InsertAsync(mongo.Database, due);
        var worker = RenewalWorker(mongo.Database);

        await worker.Service.ProcessDueSubscriptionsAsync();

        (await Service(mongo.Database).GetByIdAsync(due.Id))!.UntilDate.ShouldBe(due.UntilDate);
        worker.Sent.ShouldBeEmpty();
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, BotId)).ShouldBe(0);
    }

    [RequiresMongoDbFact]
    public async Task Cancelled_and_bot_cancelled_subscriptions_are_not_renewed()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var user = BotSubscription("u", Now - 10);
        user.Canceled = true;
        var bot = BotSubscription("b", Now - 10);
        bot.BotCanceled = true;
        await InsertAsync(mongo.Database, user);
        await InsertAsync(mongo.Database, bot);
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, UserId, 100);

        await RenewalWorker(mongo.Database).Service.ProcessDueSubscriptionsAsync();

        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserId)).ShouldBe(100);
    }

    [RequiresMongoDbFact]
    public async Task A_channel_subscription_renews_and_moves_the_member_period()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await InsertAsync(mongo.Database, ChannelSubscription(Now - 10, amount: 10));
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, UserId, 10);
        var worker = RenewalWorker(mongo.Database, Member(left: false));

        await worker.Service.ProcessDueSubscriptionsAsync();

        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserId)).ShouldBe(0);
        worker.Bus.Verify(b => b.PublishAsync(It.IsAny<ExtendChannelMemberSubscriptionCommand>(), It.IsAny<CancellationToken>()), Times.Once);
        var revenue = await mongo.Database.GetCollection<ChannelRevenueTransactionDocument>(ChannelRevenueHelper.TransactionCollection)
            .Find(FilterDefinition<ChannelRevenueTransactionDocument>.Empty).SingleAsync();
        revenue.SubscriptionPeriod.ShouldBe(Month);
        revenue.SubscriptionId.ShouldBe(StarsSubscriptionService.BuildId(UserId, ChannelId));
        ChannelRevenueHelper.ToTl(revenue).SubscriptionPeriod.ShouldBe(Month);
    }

    [RequiresMongoDbFact]
    public async Task A_low_balance_warning_goes_out_three_days_ahead_once()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await InsertAsync(mongo.Database, ChannelSubscription(Now + 2 * 24 * 3600, amount: 10));
        var worker = RenewalWorker(mongo.Database, Member(left: false));

        await worker.Service.ProcessDueSubscriptionsAsync();
        await worker.Service.ProcessDueSubscriptionsAsync();

        worker.Sent.Count.ShouldBe(1);
        worker.Sent[0].ToPeer.PeerId.ShouldBe(UserId);
    }

    [RequiresMongoDbFact]
    public async Task A_subscriber_is_removed_once_the_retry_window_ran_out()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await InsertAsync(mongo.Database, ChannelSubscription(Now - StarsSubscriptionService.RenewalRetryWindow - 10));
        var worker = RenewalWorker(mongo.Database, Member(left: false));

        await worker.Service.ProcessDueSubscriptionsAsync();
        await worker.Service.ProcessDueSubscriptionsAsync();

        worker.Bus.Verify(b => b.PublishAsync(It.Is<LeaveChannelCommand>(c => true), It.IsAny<CancellationToken>()), Times.Once);
    }

    [RequiresMongoDbFact]
    public async Task A_cancelled_subscriber_is_removed_when_the_period_ends_but_not_during_retries()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await InsertAsync(mongo.Database, ChannelSubscription(Now - 10, canceled: true));
        await InsertAsync(mongo.Database, ChannelSubscription(Now - 10, userId: OtherUserId));
        var worker = RenewalWorker(mongo.Database, Member(left: false));

        await worker.Service.ProcessDueSubscriptionsAsync();

        worker.Bus.Verify(b => b.PublishAsync(It.IsAny<LeaveChannelCommand>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [RequiresMongoDbFact]
    public async Task The_channel_owner_is_never_removed()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await InsertAsync(mongo.Database, ChannelSubscription(Now - 10, canceled: true));
        var worker = RenewalWorker(mongo.Database, Member(left: false), creatorId: UserId);

        await worker.Service.ProcessDueSubscriptionsAsync();

        worker.Bus.Verify(b => b.PublishAsync(It.IsAny<LeaveChannelCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---- payments.getStarsSubscriptions ------------------------------------------------------------

    private static GetStarsSubscriptionsHandler ListHandler(IMongoDatabase db, IChannelMemberReadModel? member = null)
    {
        var chats = new Mock<IChatConverterService>(MockBehavior.Loose);
        chats.Setup(c => c.GetChannelListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(),
                It.IsAny<IReadOnlyCollection<IChannelMemberReadModel>?>()))
            .ReturnsAsync([new TChannel { Id = ChannelId, Title = "Paid channel" }]);
        var users = new Mock<IUserConverterService>(MockBehavior.Loose);
        users.Setup(u => u.GetUserListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(),
                It.IsAny<bool>(), It.IsAny<bool>()))
            .ReturnsAsync((IRequestWithAccessHashKeyId _, List<long> ids, bool _, bool _) =>
                ids.Select(id => new TUser { Id = id, Bot = true }).ToList());
        return new GetStarsSubscriptionsHandler(db, Service(db), Queries(member).Object, chats.Object, users.Object);
    }

    private static async Task<TStarsStatus> ListAsync(GetStarsSubscriptionsHandler handler, bool missingBalance = false, string offset = "") =>
        (TStarsStatus)Unwrap(await handler.HandleAsync(Input(), new RequestGetStarsSubscriptions
        {
            Peer = new TInputPeerSelf(),
            MissingBalance = missingBalance,
            Offset = offset
        }));

    [RequiresMongoDbFact]
    public async Task Listing_needs_input_peer_self()
    {
        using var mongo = EmbeddedMongoServer.Start();

        (await ErrorOf(() => ListHandler(mongo.Database).HandleAsync(Input(), new RequestGetStarsSubscriptions
        {
            Peer = new TInputPeerUser { UserId = OtherUserId },
            Offset = string.Empty
        }))).ShouldContain("PEER_ID_INVALID");
    }

    [RequiresMongoDbFact]
    public async Task A_bot_subscription_is_listed_with_its_bot_and_invoice()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var bot = BotSubscription("c1", Now + Month);
        bot.Photo = new TWebDocument { Url = "https://example.org/p.jpg", AccessHash = 1, Size = 1, MimeType = "image/jpeg", Attributes = [] }.ToBytes()!;
        await InsertAsync(mongo.Database, bot);

        var status = await ListAsync(ListHandler(mongo.Database));

        var item = status.Subscriptions.ShouldHaveSingleItem().ShouldBeOfType<TStarsSubscription>();
        item.Peer.ShouldBeOfType<TPeerUser>().UserId.ShouldBe(BotId);
        item.Title.ShouldBe("Gold plan");
        item.InvoiceSlug.ShouldBe("slug-c1");
        item.ChatInviteHash.ShouldBeNull();
        item.Photo.ShouldBeOfType<TWebDocument>().Url.ShouldBe("https://example.org/p.jpg");
        item.CanRefulfill.ShouldBeFalse();
        status.Users.ShouldHaveSingleItem().ShouldBeOfType<TUser>().Id.ShouldBe(BotId);
        status.Chats.ShouldBeEmpty();
    }

    [RequiresMongoDbFact]
    public async Task Can_refulfill_only_after_leaving_the_channel()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await InsertAsync(mongo.Database, ChannelSubscription(Now + Month));

        var member = (await ListAsync(ListHandler(mongo.Database, Member(left: false)))).Subscriptions[0].ShouldBeOfType<TStarsSubscription>();
        var left = (await ListAsync(ListHandler(mongo.Database, Member(left: true)))).Subscriptions[0].ShouldBeOfType<TStarsSubscription>();

        member.CanRefulfill.ShouldBeFalse();
        left.CanRefulfill.ShouldBeTrue();
        left.Peer.ShouldBeOfType<TPeerChannel>().ChannelId.ShouldBe(ChannelId);
        left.ChatInviteHash.ShouldBe("paidlink");
    }

    [RequiresMongoDbFact]
    public async Task Missing_balance_lists_only_what_the_balance_cannot_renew_and_says_how_much_is_missing()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await InsertAsync(mongo.Database, ChannelSubscription(Now + 3600, amount: 10));
        await InsertAsync(mongo.Database, BotSubscription("far", Now + Month, amount: 500));
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, UserId, 4);

        var all = await ListAsync(ListHandler(mongo.Database));
        var missing = await ListAsync(ListHandler(mongo.Database), missingBalance: true);

        all.Subscriptions.Count.ShouldBe(2);
        all.SubscriptionsMissingBalance.ShouldBe(6);
        all.Subscriptions.Cast<TStarsSubscription>().Single(s => s.Peer is TPeerChannel).MissingBalance.ShouldBeTrue();
        all.Subscriptions.Cast<TStarsSubscription>().Single(s => s.Peer is TPeerUser).MissingBalance.ShouldBeFalse();
        missing.Subscriptions.ShouldHaveSingleItem().ShouldBeOfType<TStarsSubscription>().Peer.ShouldBeOfType<TPeerChannel>();
    }

    [RequiresMongoDbFact]
    public async Task Listing_pages_with_subscriptions_next_offset()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var count = GetStarsSubscriptionsHandler.PageSize + 3;
        for (var i = 0; i < count; i++)
        {
            await InsertAsync(mongo.Database, BotSubscription($"c{i:D3}", Now + Month + (i % 4)));
        }

        var handler = ListHandler(mongo.Database);
        var first = await ListAsync(handler);
        var second = await ListAsync(handler, offset: first.SubscriptionsNextOffset!);

        first.Subscriptions.Count.ShouldBe(GetStarsSubscriptionsHandler.PageSize);
        first.SubscriptionsNextOffset.ShouldNotBeNull();
        second.Subscriptions.Count.ShouldBe(3);
        second.SubscriptionsNextOffset.ShouldBeNull();
        first.Subscriptions.Concat(second.Subscriptions).Cast<TStarsSubscription>().Select(s => s.Id).Distinct().Count().ShouldBe(count);
    }

    // ---- change / fulfill / botCancel --------------------------------------------------------------

    [RequiresMongoDbFact]
    public async Task Change_needs_input_peer_self_and_cannot_undo_a_bot_cancel()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var bot = BotSubscription("c1", Now + Month);
        bot.BotCanceled = true;
        bot.Canceled = true;
        await InsertAsync(mongo.Database, bot);
        var handler = new ChangeStarsSubscriptionHandler(Service(mongo.Database));

        (await ErrorOf(() => handler.HandleAsync(Input(), new RequestChangeStarsSubscription
        {
            Peer = new TInputPeerEmpty(), SubscriptionId = bot.Id, Canceled = true
        }))).ShouldContain("PEER_ID_INVALID");
        (await ErrorOf(() => handler.HandleAsync(Input(), new RequestChangeStarsSubscription
        {
            Peer = new TInputPeerSelf(), SubscriptionId = bot.Id, Canceled = false
        }))).ShouldContain("PEER_ID_INVALID");

        await Service(mongo.Database).SetBotCanceledAsync(bot.Id, false);
        Unwrap(await handler.HandleAsync(Input(), new RequestChangeStarsSubscription
        {
            Peer = new TInputPeerSelf(), SubscriptionId = bot.Id, Canceled = false
        })).ShouldBeOfType<TBoolTrue>();
        (await Service(mongo.Database).GetByIdAsync(bot.Id))!.Canceled.ShouldBeFalse();
    }

    [RequiresMongoDbFact]
    public async Task Fulfill_refuses_bot_subscriptions_and_other_peers()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var bot = BotSubscription("c1", Now + Month);
        await InsertAsync(mongo.Database, bot);
        await InsertAsync(mongo.Database, ChannelSubscription(Now + Month));
        var handler = new FulfillStarsSubscriptionHandler(Service(mongo.Database), Queries(Member(left: true)).Object,
            Mock.Of<ICommandBus>(), Mock.Of<IChatConverterService>(), Mock.Of<IObjectMessageSender>());

        (await ErrorOf(() => handler.HandleAsync(Input(), new RequestFulfillStarsSubscription
        {
            Peer = new TInputPeerSelf(), SubscriptionId = bot.Id
        }))).ShouldContain("PEER_ID_INVALID");
        (await ErrorOf(() => handler.HandleAsync(Input(), new RequestFulfillStarsSubscription
        {
            Peer = new TInputPeerUser { UserId = OtherUserId }, SubscriptionId = StarsSubscriptionService.BuildId(UserId, ChannelId)
        }))).ShouldContain("PEER_ID_INVALID");
    }

    [RequiresMongoDbFact]
    public async Task Bot_cancel_by_charge_flags_the_subscription()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var bot = BotSubscription("c1", Now + Month);
        await InsertAsync(mongo.Database, bot);
        var handler = BotCancelHandler(mongo.Database);

        (await ErrorOf(() => handler.HandleAsync(Input(BotId), new RequestBotCancelStarsSubscription
        {
            UserId = new TInputUser { UserId = UserId }, ChargeId = "nope"
        }))).ShouldContain("CHARGE_ID_INVALID");

        Unwrap(await handler.HandleAsync(Input(BotId), new RequestBotCancelStarsSubscription
        {
            UserId = new TInputUser { UserId = UserId }, ChargeId = "c1"
        })).ShouldBeOfType<TBoolTrue>();
        var stored = await Service(mongo.Database).GetByIdAsync(bot.Id);
        stored!.BotCanceled.ShouldBeTrue();
        stored.Canceled.ShouldBeTrue();
    }

    private static BotCancelStarsSubscriptionHandler BotCancelHandler(IMongoDatabase db)
    {
        var queries = new Mock<IQueryProcessor>();
        var bot = new Mock<IUserReadModel>();
        bot.SetupGet(b => b.Bot).Returns(true);
        var user = new Mock<IUserReadModel>();
        queries.Setup(q => q.ProcessAsync(It.Is<GetUserByIdQuery>(x => x.UserId == BotId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(bot.Object);
        queries.Setup(q => q.ProcessAsync(It.Is<GetUserByIdQuery>(x => x.UserId != BotId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(user.Object);
        return new BotCancelStarsSubscriptionHandler(new PeerHelper(), queries.Object, Service(db));
    }

    private static Task<IObject> BotCancel(BotCancelStarsSubscriptionHandler handler, string chargeId, bool restore = false,
        long callerId = BotId) =>
        handler.HandleAsync(Input(callerId), new RequestBotCancelStarsSubscription
        {
            UserId = new TInputUser { UserId = UserId }, ChargeId = chargeId, Restore = restore
        });

    [RequiresMongoDbFact]
    public async Task Bot_cancel_is_for_bots_only()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await InsertAsync(mongo.Database, BotSubscription("c1", Now + Month));

        (await ErrorOf(() => BotCancel(BotCancelHandler(mongo.Database), "c1", callerId: UserId)))
            .ShouldContain("USER_BOT_REQUIRED");
        (await Service(mongo.Database).GetBotSubscriptionByChargeAsync(BotId, UserId, "c1"))!.BotCanceled.ShouldBeFalse();
    }

    [RequiresMongoDbFact]
    public async Task Bot_cancel_needs_a_real_subscriber()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await InsertAsync(mongo.Database, BotSubscription("c1", Now + Month));
        var handler = BotCancelHandler(mongo.Database);

        foreach (IInputUser user in new IInputUser[] { new TInputUserEmpty(), new TInputUserSelf() })
        {
            (await ErrorOf(() => handler.HandleAsync(Input(BotId), new RequestBotCancelStarsSubscription
            {
                UserId = user, ChargeId = "c1"
            }))).ShouldContain("USER_ID_INVALID");
        }
    }

    [RequiresMongoDbFact]
    public async Task Bot_cancel_that_changes_nothing_is_subscription_not_modified()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await InsertAsync(mongo.Database, BotSubscription("c1", Now + Month));
        var handler = BotCancelHandler(mongo.Database);

        (await ErrorOf(() => BotCancel(handler, "c1", restore: true))).ShouldContain("SUBSCRIPTION_NOT_MODIFIED");
        Unwrap(await BotCancel(handler, "c1")).ShouldBeOfType<TBoolTrue>();
        (await ErrorOf(() => BotCancel(handler, "c1"))).ShouldContain("SUBSCRIPTION_NOT_MODIFIED");
        Unwrap(await BotCancel(handler, "c1", restore: true)).ShouldBeOfType<TBoolTrue>();
        (await Service(mongo.Database).GetBotSubscriptionByChargeAsync(BotId, UserId, "c1"))!.BotCanceled.ShouldBeFalse();
    }

    // ---- invoices ----------------------------------------------------------------------------------

    private static TInvoice Invoice(int? period, long amount) => new()
    {
        Currency = BotInvoiceHelper.StarsCurrency,
        Prices = [new TLabeledPrice { Label = "Plan", Amount = amount }],
        SubscriptionPeriod = period
    };

    [Fact]
    public void Subscription_invoices_need_the_monthly_period_and_a_capped_price()
    {
        BotInvoiceHelper.IsValidSubscription(Invoice(null, 50_000)).ShouldBeTrue();
        BotInvoiceHelper.IsValidSubscription(Invoice(Month, ChatInviteSubscriptionPricing.MaxAmount)).ShouldBeTrue();
        BotInvoiceHelper.IsValidSubscription(Invoice(Month, ChatInviteSubscriptionPricing.MaxAmount + 1)).ShouldBeFalse();
        BotInvoiceHelper.IsValidSubscription(Invoice(Month - 1, 10)).ShouldBeFalse();
    }

    [Fact]
    public void A_subscription_invoice_cannot_be_sent_as_a_message()
    {
        Should.Throw<Exception>(() => BotInvoiceHelper.EnsureNotSubscription(Invoice(Month, 10)))
            .Message.ShouldContain("SUBSCRIPTION_EXPORT_MISSING");
        Should.NotThrow(() => BotInvoiceHelper.EnsureNotSubscription(Invoice(null, 10)));
    }

    [RequiresMongoDbFact]
    public async Task Export_invoice_refuses_an_invalid_subscription()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var queries = new Mock<IQueryProcessor>();
        var bot = new Mock<IUserReadModel>();
        bot.SetupGet(b => b.Bot).Returns(true);
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetUserByIdQuery>(), It.IsAny<CancellationToken>())).ReturnsAsync(bot.Object);
        var handler = new ExportInvoiceHandler(mongo.Database, queries.Object);

        Task Export(int? period, long amount) => handler.HandleAsync(Input(BotId), new RequestExportInvoice
        {
            InvoiceMedia = new TInputMediaInvoice
            {
                Title = "Plan", Description = "Plan", Invoice = Invoice(period, amount),
                Payload = new byte[] { 1 }, ProviderData = new TDataJSON { Data = "{}" }
            }
        });

        (await ErrorOf(() => Export(Month - 1, 10))).ShouldContain("STARS_INVOICE_INVALID");
        (await ErrorOf(() => Export(Month, ChatInviteSubscriptionPricing.MaxAmount + 1))).ShouldContain("STARS_INVOICE_INVALID");
        Unwrap(await handler.HandleAsync(Input(BotId), new RequestExportInvoice
        {
            InvoiceMedia = new TInputMediaInvoice
            {
                Title = "Plan", Description = "Plan", Invoice = Invoice(Month, 10),
                Payload = new byte[] { 1 }, ProviderData = new TDataJSON { Data = "{}" }
            }
        })).ShouldBeOfType<TExportedInvoice>();
    }

    // ---- payments.getStarsTransactions(subscription_id) -------------------------------------------

    [RequiresMongoDbFact]
    public async Task Transactions_of_someone_elses_subscription_are_refused()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var other = ChannelSubscription(Now + Month, userId: OtherUserId);
        var own = ChannelSubscription(Now + Month);
        await InsertAsync(mongo.Database, other);
        await InsertAsync(mongo.Database, own);
        await StarsBalanceHelper.AddTransactionAsync(mongo.Database, UserId, -10, subscriptionId: own.Id, subscriptionPeriod: Month);
        await StarsBalanceHelper.AddTransactionAsync(mongo.Database, UserId, -3);
        var users = new Mock<IUserConverterService>(MockBehavior.Loose);
        users.Setup(u => u.GetUserListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(),
            It.IsAny<bool>(), It.IsAny<bool>())).ReturnsAsync([]);
        var chats = new Mock<IChatConverterService>(MockBehavior.Loose);
        chats.Setup(c => c.GetChannelListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(),
            It.IsAny<IReadOnlyCollection<IChannelMemberReadModel>?>())).ReturnsAsync([]);
        var handler = new GetStarsTransactionsHandler(mongo.Database, new PeerHelper(), Queries().Object, users.Object, chats.Object,
            Service(mongo.Database));

        Task<IObject> Get(string id) => handler.HandleAsync(Input(), new RequestGetStarsTransactions
        {
            Peer = new TInputPeerSelf(), SubscriptionId = id, Offset = string.Empty, Limit = 10
        });

        (await ErrorOf(() => Get(other.Id))).ShouldContain("SUBSCRIPTION_ID_INVALID");
        (await ErrorOf(() => Get("missing"))).ShouldContain("SUBSCRIPTION_ID_INVALID");
        var status = (TStarsStatus)Unwrap(await Get(own.Id));
        status.History.ShouldHaveSingleItem().ShouldBeOfType<TStarsTransaction>().SubscriptionPeriod.ShouldBe(Month);
    }

    // ---- STARS_SUBSCRIPTION_LOW_BALANCE ------------------------------------------------------------

    private static StarsSubscriptionSuggestionService Suggestions(IMongoDatabase db, params string[] dismissed)
    {
        var store = new Mock<IDismissedSuggestionAppService>();
        store.Setup(s => s.GetDismissedAsync(It.IsAny<long>())).ReturnsAsync(dismissed.ToHashSet());
        return new StarsSubscriptionSuggestionService(db, Service(db), store.Object);
    }

    [RequiresMongoDbFact]
    public async Task The_low_balance_suggestion_follows_the_shortfall_and_dismissal()
    {
        using var mongo = EmbeddedMongoServer.Start();
        (await Suggestions(mongo.Database).IsLowBalancePendingAsync(UserId)).ShouldBeFalse();

        await InsertAsync(mongo.Database, ChannelSubscription(Now + 3600, amount: 10));
        (await Suggestions(mongo.Database).IsLowBalancePendingAsync(UserId)).ShouldBeTrue();
        (await Suggestions(mongo.Database, StarsSubscriptionSuggestionService.LowBalanceSuggestion).IsLowBalancePendingAsync(UserId)).ShouldBeFalse();

        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, UserId, 10);
        (await Suggestions(mongo.Database).IsLowBalancePendingAsync(UserId)).ShouldBeFalse();
    }

    // ---- importer read model -----------------------------------------------------------------------

    [Fact]
    public async Task A_renewal_moves_the_importer_period_end()
    {
        var model = new ChatInviteImporterReadModel();
        var imported = new Mock<IDomainEvent<ChatInviteAggregate, ChatInviteId, ChatInviteImportedEvent>>();
        imported.SetupGet(e => e.AggregateEvent).Returns(new ChatInviteImportedEvent(
            RequestInfo.Empty with { UserId = UserId }, ChannelId, OtherUserId, 5, ChatInviteRequestState.NoApprovalRequired,
            0, 1, "paidlink", 100, true, 1000, 0, 0));
        await model.ApplyAsync(Mock.Of<IReadModelContext>(), imported.Object, default);
        model.SubscriptionUntilDate.ShouldBe(1000);

        var extended = new Mock<IDomainEvent<ChannelMemberAggregate, ChannelMemberId, ChannelMemberSubscriptionExtendedEvent>>();
        extended.SetupGet(e => e.AggregateEvent).Returns(new ChannelMemberSubscriptionExtendedEvent(
            RequestInfo.Empty, ChannelId, UserId, 1000 + Month));
        await model.ApplyAsync(Mock.Of<IReadModelContext>(), extended.Object, default);

        model.SubscriptionUntilDate.ShouldBe(1000 + Month);
    }

    [Fact]
    public async Task A_renewal_of_a_member_without_an_importer_record_creates_none()
    {
        var model = new ChatInviteImporterReadModel();
        var context = new Mock<IReadModelContext>();
        context.SetupGet(c => c.IsNew).Returns(true);
        var extended = new Mock<IDomainEvent<ChannelMemberAggregate, ChannelMemberId, ChannelMemberSubscriptionExtendedEvent>>();
        extended.SetupGet(e => e.AggregateEvent).Returns(new ChannelMemberSubscriptionExtendedEvent(
            RequestInfo.Empty, ChannelId, UserId, 1000));

        await model.ApplyAsync(context.Object, extended.Object, default);

        context.Verify(c => c.MarkForDeletion(), Times.Once);
    }

    // ---- help.getAppConfig -------------------------------------------------------------------------

    private static GetAppConfigHandler AppConfigHandler(IMongoDatabase db)
    {
        var config = new Mock<IAppConfigHelper>();
        config.Setup(c => c.GetAppConfig()).Returns(new TJsonObject
        {
            Value =
            [
                new TJsonObjectValue { Key = "pending_suggestions", Value = new TJsonArray { Value = [new TJsonString { Value = "VALIDATE_PASSWORD" }] } },
                new TJsonObjectValue { Key = "stars_subscription_amount_max", Value = new TJsonNumber { Value = 10000 } }
            ]
        });
        config.Setup(c => c.GetSnapshot()).Returns((config.Object.GetAppConfig(), 12345));
        return new GetAppConfigHandler(config.Object,
            Mock.Of<MyTelegram.Messenger.Services.Emoji.IEmojiSoundAppConfigBuilder>(),
            Mock.Of<MyTelegram.Messenger.Services.Transcription.ITranscriptionAppConfigBuilder>(),
            Mock.Of<MyTelegram.Messenger.Services.Premium.IPremiumPurchaseGate>(),
            Mock.Of<IStarsPurchaseGate>(),
            Suggestions(db),
            Mock.Of<IUserAppService>(),
            Mock.Of<MyTelegram.Messenger.Services.Interfaces.IDismissedSuggestionAppService>(),
            Mock.Of<MyTelegram.Messenger.Services.Interfaces.IFactCheckService>());
    }

    private static List<string> PendingSuggestions(MyTelegram.Schema.Help.TAppConfig config) =>
        ((TJsonArray)((TJsonObject)config.Config).Value.OfType<TJsonObjectValue>().Single(p => p.Key == "pending_suggestions").Value)
        .Value.OfType<TJsonString>().Select(p => p.Value).ToList();

    [RequiresMongoDbFact]
    public async Task App_config_carries_the_low_balance_suggestion_and_a_different_hash()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var request = new MyTelegram.Schema.Help.RequestGetAppConfig { Hash = 0 };

        var before = (MyTelegram.Schema.Help.TAppConfig)Unwrap(await AppConfigHandler(mongo.Database).HandleAsync(Input(), request));
        await InsertAsync(mongo.Database, ChannelSubscription(Now + 3600, amount: 10));
        var after = (MyTelegram.Schema.Help.TAppConfig)Unwrap(await AppConfigHandler(mongo.Database).HandleAsync(Input(), request));

        PendingSuggestions(before).ShouldBe(["VALIDATE_PASSWORD"]);
        PendingSuggestions(after).ShouldBe(["VALIDATE_PASSWORD", StarsSubscriptionSuggestionService.LowBalanceSuggestion]);
        after.Hash.ShouldNotBe(before.Hash);
        Unwrap(await AppConfigHandler(mongo.Database).HandleAsync(Input(), new MyTelegram.Schema.Help.RequestGetAppConfig { Hash = after.Hash }))
            .ShouldBeOfType<MyTelegram.Schema.Help.TAppConfigNotModified>();
    }

    // ---- payments.sendStarsForm(inputInvoiceChatInviteSubscription) --------------------------------

    private static (SendStarsFormHandler Handler, Mock<ICommandBus> Bus) StarsFormHandler(IMongoDatabase db,
        IBotInvoicePaymentService? botPayments = null, IObjectMessageSender? sender = null)
    {
        var queries = Queries(member: null);
        var invite = new Mock<IChatInviteReadModel>();
        invite.SetupGet(i => i.PeerId).Returns(ChannelId);
        invite.SetupGet(i => i.InviteId).Returns(5);
        invite.SetupGet(i => i.Link).Returns("paidlink");
        invite.SetupGet(i => i.SubscriptionPricingAmount).Returns(10);
        invite.SetupGet(i => i.SubscriptionPricingPeriod).Returns(Month);
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetChatInviteByLinkQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(invite.Object);
        var chats = new Mock<IChatConverterService>();
        chats.Setup(c => c.GetChannelAsync(It.IsAny<IRequestWithAccessHashKeyId>(), ChannelId, false, false, It.IsAny<bool>()))
            .ReturnsAsync(new TChannel { Id = ChannelId, Title = "Paid channel" });
        var bus = new Mock<ICommandBus>();
        var handler = new SendStarsFormHandler(db, Mock.Of<IMessageAppService>(), new PeerHelper(), Mock.Of<IServiceProvider>(),
            sender ?? Mock.Of<IObjectMessageSender>(), bus.Object, queries.Object,
            botPayments ?? Mock.Of<IBotInvoicePaymentService>(), Service(db),
            Microsoft.Extensions.Options.Options.Create(new MyTelegram.Messenger.Options.PremiumOptions()),
            Mock.Of<MyTelegram.Messenger.Services.Premium.IPremiumPurchaseGate>(),
            Mock.Of<MyTelegram.Messenger.Services.Premium.IPremiumGiftService>(), chats.Object, Forms(db),
            Mock.Of<MyTelegram.Messenger.Services.StarGifts.IStarGiftPurchaseService>(),
            Mock.Of<MyTelegram.Messenger.Services.StarGifts.IStarGiftCollectibleService>(),
            Mock.Of<MyTelegram.Messenger.Services.StarGifts.IStarGiftAuctionService>(),
            Mock.Of<MyTelegram.Messenger.Services.PaidMedia.IPaidMediaService>());
        return (handler, bus);
    }

    [RequiresMongoDbFact]
    public async Task A_paid_link_needs_its_form_id()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, UserId, 100);

        (await ErrorOf(() => StarsFormHandler(mongo.Database).Handler.HandleAsync(Input(), new RequestSendStarsForm
        {
            FormId = 0, Invoice = new TInputInvoiceChatInviteSubscription { Hash = "paidlink" }
        }))).ShouldContain("FORM_ID_EMPTY");
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserId)).ShouldBe(100);
    }

    [RequiresMongoDbFact]
    public async Task Paying_a_link_joins_without_a_second_rpc_result_and_returns_the_channel()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, UserId, 100);
        var (handler, bus) = StarsFormHandler(mongo.Database);

        var formId = await Forms(mongo.Database).IssueForInviteAsync(UserId, "paidlink", 10, Month);
        var result = (TPaymentResult)Unwrap(await handler.HandleAsync(Input(), new RequestSendStarsForm
        {
            FormId = formId, Invoice = new TInputInvoiceChatInviteSubscription { Hash = "paidlink" }
        }));

        var updates = result.Updates.ShouldBeOfType<TUpdates>();
        updates.Updates.ShouldHaveSingleItem().ShouldBeOfType<TUpdateChannel>().ChannelId.ShouldBe(ChannelId);
        updates.Chats.ShouldHaveSingleItem().ShouldBeOfType<TChannel>().Id.ShouldBe(ChannelId);
        bus.Verify(b => b.PublishAsync(It.Is<ImportChatInviteCommand>(c => c.RequestInfo.ReqMsgId != 0 && c.RequestInfo.ReqMsgId != 777 && c.RequestInfo.AuthKeyId == 0 && c.RequestInfo.PermAuthKeyId == 0), It.IsAny<CancellationToken>()), Times.Once);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserId)).ShouldBe(90);
        (await ChannelRevenueHelper.GetBalanceAsync(mongo.Database, ChannelId, ChannelRevenueHelper.StarsCurrency)).Current.ShouldBe(10);
    }

    [RequiresMongoDbFact]
    public async Task Paying_without_enough_stars_moves_nothing()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, UserId, 5);
        var (handler, bus) = StarsFormHandler(mongo.Database);

        var formId = await Forms(mongo.Database).IssueForInviteAsync(UserId, "paidlink", 10, Month);
        (await ErrorOf(() => handler.HandleAsync(Input(), new RequestSendStarsForm
        {
            FormId = formId, Invoice = new TInputInvoiceChatInviteSubscription { Hash = "paidlink" }
        }))).ShouldContain("BALANCE_TOO_LOW");
        bus.Verify(b => b.PublishAsync(It.IsAny<ImportChatInviteCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static GetPaymentFormHandler PaymentFormHandler(IMongoDatabase db)
    {
        var queries = Queries();
        var invite = new Mock<IChatInviteReadModel>();
        invite.SetupGet(i => i.PeerId).Returns(ChannelId);
        invite.SetupGet(i => i.SubscriptionPricingAmount).Returns(10);
        invite.SetupGet(i => i.SubscriptionPricingPeriod).Returns(Month);
        invite.SetupGet(i => i.Link).Returns("paidlink");
        queries.Setup(q => q.ProcessAsync(It.IsAny<GetChatInviteByLinkQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(invite.Object);
        return new GetPaymentFormHandler(db,
            Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions()), new PeerHelper(), queries.Object,
            Mock.Of<IUserConverterService>(), NullLogger<GetPaymentFormHandler>.Instance,
            Microsoft.Extensions.Options.Options.Create(new MyTelegram.Messenger.Options.PremiumOptions()),
            Mock.Of<MyTelegram.Messenger.Services.Premium.IPremiumPurchaseGate>(),
            Mock.Of<MyTelegram.Messenger.Services.Premium.IPremiumCardCheckout>(),
            Mock.Of<MyTelegram.Messenger.Services.Premium.IPremiumBotService>(),
            Mock.Of<IStarsPurchaseGate>(), Mock.Of<IPurchasePricing>(), Forms(db),
            Mock.Of<MyTelegram.Messenger.Services.StarGifts.IStarGiftPurchaseService>(),
            Mock.Of<MyTelegram.Messenger.Services.StarGifts.IStarGiftCollectibleService>(),
            Mock.Of<MyTelegram.Messenger.Services.StarGifts.IStarGiftAuctionService>(),
            Mock.Of<MyTelegram.Messenger.Services.PaidMedia.IPaidMediaService>(),
            Mock.Of<MyTelegram.Messenger.Services.TwoFactor.ITwoFactorService>());
    }

    [RequiresMongoDbFact]
    public async Task A_premium_gift_form_survives_low_balance_and_only_one_concurrent_checkout_succeeds()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var invoice = new TInputInvoicePremiumGiftStars { UserId = new TInputUserSelf(), Months = 12 };
        var form = (TPaymentFormStars)Unwrap(await PaymentFormHandler(mongo.Database).HandleAsync(Input(),
            new RequestGetPaymentForm { Invoice = invoice }));
        var balances = new List<(long UserId, long Amount, int Nanos)>();
        var (handler, _) = StarsFormHandler(mongo.Database, sender: PaymentSender(mongo.Database, balances));
        Task<IObject> Pay(long userId = UserId, int months = 12) => handler.HandleAsync(Input(userId), new RequestSendStarsForm
        {
            FormId = form.FormId, Invoice = new TInputInvoicePremiumGiftStars { UserId = new TInputUserSelf(), Months = months }
        });
        (await ErrorOf(() => Pay(OtherUserId))).ShouldContain("FORM_EXPIRED");
        (await ErrorOf(() => Pay(months: 3))).ShouldContain("FORM_EXPIRED");
        (await ErrorOf(() => Pay())).ShouldContain("BALANCE_TOO_LOW");
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, UserId, 5000);
        var attempts = new[] { Pay(), Pay() };
        (await ErrorOf(() => Task.WhenAll(attempts))).ShouldContain("FORM_SUBMIT_DUPLICATE");
        attempts.Count(attempt => attempt.IsCompletedSuccessfully).ShouldBe(1);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserId)).ShouldBe(2500);
        balances.Single().ShouldBe((UserId, 2500L, 0));
    }

    private static IObjectMessageSender PaymentSender(IMongoDatabase db, List<(long UserId, long Amount, int Nanos)> balances)
    {
        var sender = new Mock<IObjectMessageSender>();
        sender.Setup(target => target.PushMessageToPeerAsync(It.IsAny<Peer>(), It.IsAny<TUpdates>(), It.IsAny<long?>(),
                It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int?>(),
                It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()))
            .Callback<Peer, TUpdates, long?, long?, long?, long?, int, int?, long, PushData?, List<long>?>((peer, data, _, _, _, _, _, _, _, _, _) =>
            {
                foreach (var update in data.Updates)
                {
                    if (update is TUpdateStarsBalance { Balance: TStarsAmount amount })
                        balances.Add((peer.PeerId, amount.Amount, amount.Nanos));
                    if (update is TUpdateBotPrecheckoutQuery query && peer.PeerId == BotId)
                        db.GetCollection<BsonDocument>("pending_precheckout_queries").UpdateOne(
                            new BsonDocument("query_id", query.QueryId),
                            Builders<BsonDocument>.Update.Set("responded_at", Now).Set("success", true));
                }
            }).Returns(Task.CompletedTask);
        return sender.Object;
    }

    [RequiresMongoDbFact]
    public async Task A_threaded_bot_sale_pushes_each_wallet_once_and_rejects_a_repeat()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var database = mongo.Database;
        var slug = await SaveBotInvoiceAsync(database, null, 10);
        var formId = await PaidMediaPaymentForms.IssueAsync(database, UserId, $"invoice:{BotInvoiceHelper.MakeSlugId(slug)}", 10);
        await database.GetCollection<BsonDocument>("botfather-bot-state").InsertOneAsync(
            new BsonDocument { { "BotUserId", BotId }, { "ForumView", true } });
        await StarsBalanceHelper.AddBalanceAsync(database, UserId, 30);
        var balances = new List<(long UserId, long Amount, int Nanos)>();
        var sender = PaymentSender(database, balances);
        var queries = Queries();
        var bot = new Mock<IUserReadModel>();
        bot.SetupGet(user => user.Bot).Returns(true);
        bot.SetupGet(user => user.UserId).Returns(BotId);
        queries.Setup(processor => processor.ProcessAsync(It.IsAny<GetUserByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(bot.Object);
        var payments = new BotInvoicePaymentService(database, new PeerHelper(), queries.Object, sender,
            Mock.Of<IMessageAppService>(), Mock.Of<ICommandBus>(), Mock.Of<IIdGenerator>(), Service(database),
            NullLogger<BotInvoicePaymentService>.Instance);
        var (handler, _) = StarsFormHandler(database, payments, sender);
        Task<IObject> Pay() => handler.HandleAsync(Input(), new RequestSendStarsForm
        {
            Invoice = new TInputInvoiceSlug { Slug = slug }, FormId = formId
        });
        Unwrap(await Pay()).ShouldBeOfType<TPaymentResult>();
        (await ErrorOf(Pay)).ShouldContain("FORM_SUBMIT_DUPLICATE");
        balances.Single(entry => entry.UserId == UserId).ShouldBe((UserId, 20L, 0));
        balances.Single(entry => entry.UserId == BotId).ShouldBe((BotId, 8L, 500000000));

        await database.GetCollection<BsonDocument>("botfather-bot-state").UpdateOneAsync(
            new BsonDocument("BotUserId", BotId), Builders<BsonDocument>.Update.Set("ForumView", false));
        var sale = await database.GetCollection<StarsTransactionDocument>("star-transactions")
            .Find(row => row.UserId == BotId).SingleAsync();
        var refunds = new RefundStarsChargeHandler(database, new PeerHelper(), queries.Object,
            Mock.Of<IMessageAppService>(), sender, NullLogger<RefundStarsChargeHandler>.Instance);
        Task<IObject> Refund() => refunds.HandleAsync(Input(BotId), new RequestRefundStarsCharge
        {
            UserId = new TInputUser { UserId = UserId }, ChargeId = sale.TransactionId
        });
        (await ErrorOf(Refund)).ShouldContain("BALANCE_TOO_LOW");
        await StarsBalanceHelper.AddBalanceAsync(database, BotId, 2);
        Unwrap(await Refund()).ShouldBeOfType<TUpdates>();
        (await ErrorOf(Refund)).ShouldContain("CHARGE_ALREADY_REFUNDED");
        (await StarsBalanceHelper.GetBalanceAsync(database, UserId)).ShouldBe(30);
        var remaining = await StarsBalanceHelper.GetAmountAsync(database, BotId);
        (remaining.Amount, remaining.Nanos).ShouldBe((0L, 500000000));
    }

    [RequiresMongoDbFact]
    public async Task The_payment_form_of_a_paid_link_is_a_subscription_form()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var handler = PaymentFormHandler(mongo.Database);

        var form = (TPaymentFormStars)Unwrap(await handler.HandleAsync(Input(), new RequestGetPaymentForm
        {
            Invoice = new TInputInvoiceChatInviteSubscription { Hash = "paidlink" }
        }));

        form.Invoice.ShouldBeOfType<TInvoice>().SubscriptionPeriod.ShouldBe(Month);
        // The id is a real, pinned form: it passes validation for the quoted price only.
        await Forms(mongo.Database).ValidateForInviteAsync(form.FormId, UserId, "paidlink", 10);
        (await ErrorOf(() => Forms(mongo.Database).ValidateForInviteAsync(form.FormId, UserId, "paidlink", 11)))
            .ShouldContain("STARS_FORM_AMOUNT_MISMATCH");
    }

    // ---- subscription forms: FORM_EXPIRED / STARS_FORM_AMOUNT_MISMATCH -----------------------------

    private static StarsSubscriptionFormService Forms(IMongoDatabase db) => new(db);

    private static Task<IObject> PayLink(SendStarsFormHandler handler, long formId) =>
        handler.HandleAsync(Input(), new RequestSendStarsForm
        {
            FormId = formId, Invoice = new TInputInvoiceChatInviteSubscription { Hash = "paidlink" }
        });

    [RequiresMongoDbFact]
    public async Task A_link_form_that_is_unknown_old_foreign_or_for_another_link_is_expired()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, UserId, 100);
        var (handler, bus) = StarsFormHandler(mongo.Database);
        var forms = Forms(mongo.Database);

        var old = await forms.IssueForInviteAsync(UserId, "paidlink", 10, Month);
        await mongo.Database.GetCollection<StarsSubscriptionFormDocument>(StarsSubscriptionFormService.CollectionName)
            .UpdateOneAsync(x => x.FormId == old, Builders<StarsSubscriptionFormDocument>.Update
                .Set(x => x.Date, Now - (long)StarsSubscriptionFormService.Lifetime.TotalSeconds - 1));
        var foreign = await forms.IssueForInviteAsync(OtherUserId, "paidlink", 10, Month);
        var otherLink = await forms.IssueForInviteAsync(UserId, "otherlink", 10, Month);

        foreach (var formId in new[] { 12345L, old, foreign, otherLink })
        {
            (await ErrorOf(() => PayLink(handler, formId))).ShouldContain("FORM_EXPIRED");
        }

        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserId)).ShouldBe(100);
        bus.Verify(b => b.PublishAsync(It.IsAny<ImportChatInviteCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [RequiresMongoDbFact]
    public async Task A_link_form_quoting_another_price_is_an_amount_mismatch()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, UserId, 100);
        var (handler, bus) = StarsFormHandler(mongo.Database);
        var formId = await Forms(mongo.Database).IssueForInviteAsync(UserId, "paidlink", 7, Month);

        var exception = await Should.ThrowAsync<RpcException>(() => PayLink(handler, formId));
        exception.RpcError.ErrorCode.ShouldBe(406);
        exception.RpcError.Message.ShouldBe("STARS_FORM_AMOUNT_MISMATCH");
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserId)).ShouldBe(100);
        bus.Verify(b => b.PublishAsync(It.IsAny<ImportChatInviteCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static async Task<string> SaveBotInvoiceAsync(IMongoDatabase db, int? period, long amount)
    {
        var document = BotInvoiceHelper.Create(new TInputMediaInvoice
        {
            Title = "Plan", Description = "Plan", Invoice = Invoice(period, amount),
            Payload = new byte[] { 1 }, ProviderData = new TDataJSON { Data = "{}" }
        }, BotId, BotId, 0, 0);
        await BotInvoiceHelper.SaveAsync(db, document);
        return document.Slug;
    }

    [RequiresMongoDbFact]
    public async Task A_bot_subscription_is_paid_only_with_its_own_current_form()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var slug = await SaveBotInvoiceAsync(mongo.Database, Month, 7);
        var botPayments = new Mock<IBotInvoicePaymentService>();
        botPayments.Setup(b => b.CanHandleAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputInvoice>())).ReturnsAsync(true);
        botPayments.Setup(b => b.PayAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputInvoice>(), null, null, 0, It.IsAny<long>()))
            .ReturnsAsync(new TPaymentResult { Updates = new TUpdates { Updates = [], Users = [], Chats = [] } });
        var (handler, _) = StarsFormHandler(mongo.Database, botPayments.Object);
        var forms = Forms(mongo.Database);
        Task<IObject> Pay(long formId) => handler.HandleAsync(Input(), new RequestSendStarsForm
        {
            FormId = formId, Invoice = new TInputInvoiceSlug { Slug = slug }
        });

        (await ErrorOf(() => Pay(0))).ShouldContain("FORM_ID_EMPTY");
        (await ErrorOf(() => Pay(4242))).ShouldContain("FORM_EXPIRED");
        var staleQuote = await forms.IssueForInvoiceAsync(UserId, slug, 5, Month);
        (await ErrorOf(() => Pay(staleQuote))).ShouldContain("STARS_FORM_AMOUNT_MISMATCH");
        botPayments.Verify(b => b.PayAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputInvoice>(), null, null, 0, It.IsAny<long>()), Times.Never);

        Unwrap(await Pay(await forms.IssueForInvoiceAsync(UserId, slug, 7, Month))).ShouldBeOfType<TPaymentResult>();
        botPayments.Verify(b => b.PayAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputInvoice>(), null, null, 0, It.IsAny<long>()), Times.Once);
    }

    [RequiresMongoDbFact]
    public async Task A_one_off_bot_invoice_passes_the_form_to_the_payment_service()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var slug = await SaveBotInvoiceAsync(mongo.Database, null, 7);
        var botPayments = new Mock<IBotInvoicePaymentService>();
        botPayments.Setup(b => b.CanHandleAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputInvoice>())).ReturnsAsync(true);
        botPayments.Setup(b => b.PayAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputInvoice>(), null, null, 0, 4242))
            .ReturnsAsync(new TPaymentResult { Updates = new TUpdates { Updates = [], Users = [], Chats = [] } });
        var (handler, _) = StarsFormHandler(mongo.Database, botPayments.Object);

        Unwrap(await handler.HandleAsync(Input(), new RequestSendStarsForm
        {
            FormId = 4242, Invoice = new TInputInvoiceSlug { Slug = slug }
        })).ShouldBeOfType<TPaymentResult>();
    }

    [Fact]
    public void Server_issued_commands_never_share_a_request_id()
    {
        var info = RequestInfo.Empty with { UserId = UserId, ReqMsgId = 777, AuthKeyId = 5, PermAuthKeyId = 6, ConnectionId = "c" };

        var first = StarsSubscriptionJoinUpdates.Detached(info);
        var second = StarsSubscriptionJoinUpdates.Detached(info);

        first.ReqMsgId.ShouldNotBe(second.ReqMsgId);
        first.ReqMsgId.ShouldNotBe(0);
        first.UserId.ShouldBe(UserId);
        (first.AuthKeyId, first.PermAuthKeyId, first.SessionId, first.ConnectionId).ShouldBe((0L, 0L, 0L, string.Empty));
    }
}
