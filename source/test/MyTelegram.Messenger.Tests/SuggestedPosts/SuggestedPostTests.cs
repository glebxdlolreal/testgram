using EventFlow;
using EventFlow.Aggregates;
using EventFlow.Aggregates.ExecutionResults;
using EventFlow.Commands;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Moq;
using MyTelegram.Converters.Mappers.LatestLayer;
using MyTelegram.Converters.Responses;
using MyTelegram.Converters.TLObjects.Interfaces;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Domain.Extensions;
using MyTelegram.Domain.Shared;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.QueryServer.DomainEventHandlers;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.GeoLive;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.PaidMedia;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.Scheduled;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Tests.Scheduled;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Messages;
using MyTelegram.Services.Services;
using MyTelegram.Services.TLObjectConverters;

namespace MyTelegram.Messenger.Tests.SuggestedPosts;

/// <summary>
/// Comprehensive unit & MongoDB-backed tests for Telegram Suggested Posts
/// (https://corefork.telegram.org/api/suggested-posts): validation, commission/nanostars ledgers,
/// approval/rejection/escrow state machine, scheduled flush, early-delete refund, settlement worker,
/// edit/send-scheduled guards, mappers, and monoforum topic privacy isolation.
/// </summary>
public class SuggestedPostTests
{
    private const long BroadcastChannelId = 3_000_001;
    private const long MonoforumChannelId = 3_000_002;
    private const long CreatorUserId = 2_000_001;
    private const long AdminDmOnlyUserId = 2_000_002;
    private const long AdminFullUserId = 2_000_003;
    private const long AuthorUserId = 2_000_010;
    private const long OtherUserId = 2_000_011;
    private const long BotAdminUserId = MyTelegramConsts.BotUserInitId + 55;

    static SuggestedPostTests()
    {
        ScheduledTestSerializers.EnsureRegistered();
    }

    // =========================================================================
    // 1. Validation & Sanitization (SuggestedPostHelper)
    // =========================================================================

    [Fact]
    public void ValidateAndSanitizeForSend_rejects_non_monoforum_and_disabled_broadcast_messages()
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var regularChannel = CreateBroadcastChannel(broadcastMessagesAllowed: true);
        Should.Throw<RpcException>(() =>
            SuggestedPostHelper.ValidateAndSanitizeForSend(
                new TSuggestedPost(), regularChannel, linkedBroadcastChannel: null, sendScheduleDate: null, nowUnix: now));

        var monoforum = CreateMonoforumChannel();
        var disabledBroadcast = CreateBroadcastChannel(broadcastMessagesAllowed: false);
        Should.Throw<RpcException>(() =>
            SuggestedPostHelper.ValidateAndSanitizeForSend(
                new TSuggestedPost(), monoforum, disabledBroadcast, sendScheduleDate: null, nowUnix: now));
    }

    [Fact]
    public void ValidateAndSanitizeForSend_enforces_price_bounds_and_rejects_nonzero_nanos()
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var monoforum = CreateMonoforumChannel();
        var broadcast = CreateBroadcastChannel();

        // Stars below min (0, 4) and above max (100000) fail.
        Should.Throw<RpcException>(() =>
            SuggestedPostHelper.ValidateAndSanitizeForSend(
                new TSuggestedPost { Price = new TStarsAmount { Amount = 0, Nanos = 0 } },
                monoforum, broadcast, null, now));
        Should.Throw<RpcException>(() =>
            SuggestedPostHelper.ValidateAndSanitizeForSend(
                new TSuggestedPost { Price = new TStarsAmount { Amount = 4, Nanos = 0 } },
                monoforum, broadcast, null, now));
        Should.Throw<RpcException>(() =>
            SuggestedPostHelper.ValidateAndSanitizeForSend(
                new TSuggestedPost { Price = new TStarsAmount { Amount = 100_001, Nanos = 0 } },
                monoforum, broadcast, null, now));

        // Client-supplied nonzero nanos are forbidden.
        Should.Throw<RpcException>(() =>
            SuggestedPostHelper.ValidateAndSanitizeForSend(
                new TSuggestedPost { Price = new TStarsAmount { Amount = 10, Nanos = 500_000_000 } },
                monoforum, broadcast, null, now));

        // TON below min (10_000_000) and above max (10_000_000_000_000) fail.
        Should.Throw<RpcException>(() =>
            SuggestedPostHelper.ValidateAndSanitizeForSend(
                new TSuggestedPost { Price = new TStarsTonAmount { Amount = 9_999_999 } },
                monoforum, broadcast, null, now));
        Should.Throw<RpcException>(() =>
            SuggestedPostHelper.ValidateAndSanitizeForSend(
                new TSuggestedPost { Price = new TStarsTonAmount { Amount = 10_000_000_000_001 } },
                monoforum, broadcast, null, now));

        // Free (price = null), valid Stars (5), and valid TON (10_000_000) succeed.
        SuggestedPostHelper.ValidateAndSanitizeForSend(new TSuggestedPost(), monoforum, broadcast, null, now)!
            .Price.ShouldBeNull();
        var validStars = SuggestedPostHelper.ValidateAndSanitizeForSend(
            new TSuggestedPost { Price = new TStarsAmount { Amount = 5, Nanos = 0 } }, monoforum, broadcast, null, now)!;
        validStars.Price.ShouldBeOfType<TStarsAmount>().Amount.ShouldBe(5);
        var validTon = SuggestedPostHelper.ValidateAndSanitizeForSend(
            new TSuggestedPost { Price = new TStarsTonAmount { Amount = 10_000_000 } }, monoforum, broadcast, null, now)!;
        validTon.Price.ShouldBeOfType<TStarsTonAmount>().Amount.ShouldBe(10_000_000);
    }

    [Fact]
    public void ValidateAndSanitizeForSend_enforces_schedule_date_range_and_strips_client_flags()
    {
        var monoforum = CreateMonoforumChannel();
        var broadcast = CreateBroadcastChannel();
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Combining sendMessage.schedule_date + suggested_post is forbidden.
        Should.Throw<RpcException>(() =>
            SuggestedPostHelper.ValidateAndSanitizeForSend(
                new TSuggestedPost(), monoforum, broadcast, sendScheduleDate: now + 3600, nowUnix: now));

        // Too soon (< now + 300) and too far (> now + 2678400) fail.
        Should.Throw<RpcException>(() =>
            SuggestedPostHelper.ValidateAndSanitizeForSend(
                new TSuggestedPost { ScheduleDate = now + 60 }, monoforum, broadcast, null, now));
        Should.Throw<RpcException>(() =>
            SuggestedPostHelper.ValidateAndSanitizeForSend(
                new TSuggestedPost { ScheduleDate = now + SuggestedPostHelper.FutureMaxSeconds + 600 },
                monoforum, broadcast, null, now));

        // Client-supplied Accepted / Rejected flags are always stripped on send.
        var sanitized = SuggestedPostHelper.ValidateAndSanitizeForSend(
            new TSuggestedPost
            {
                Accepted = true,
                Rejected = true,
                ScheduleDate = now + 3600,
                Price = new TStarsAmount { Amount = 10 }
            },
            monoforum, broadcast, null, now)!;
        sanitized.Accepted.ShouldBeFalse();
        sanitized.Rejected.ShouldBeFalse();
        sanitized.ScheduleDate.ShouldBe(now + 3600);
    }

    [Fact]
    public void ValidateInputMediaOrThrow_rejects_unsupported_media_types_and_allows_photo_and_document()
    {
        Should.Throw<RpcException>(() => SuggestedPostHelper.ValidateInputMediaOrThrow(new TInputMediaPoll { Poll = new TPoll { Id = 1, Question = new TTextWithEntities { Text = "q", Entities = [] }, Answers = [] } }));
        Should.Throw<RpcException>(() => SuggestedPostHelper.ValidateInputMediaOrThrow(new TInputMediaGeoLive { GeoPoint = new TInputGeoPointEmpty() }));
        Should.Throw<RpcException>(() => SuggestedPostHelper.ValidateInputMediaOrThrow(new TInputMediaPaidMedia { StarsAmount = 10, ExtendedMedia = [] }));
        Should.Throw<RpcException>(() => SuggestedPostHelper.ValidateInputMediaOrThrow(new TInputMediaGame { Id = new TInputGameShortName { BotId = new TInputUserEmpty(), ShortName = "g" } }));
        Should.Throw<RpcException>(() => SuggestedPostHelper.ValidateInputMediaOrThrow(new TInputMediaDice { Emoticon = "🎲" }));
        Should.Throw<RpcException>(() => SuggestedPostHelper.ValidateInputMediaOrThrow(new TInputMediaInvoice { Title = "t", Description = "d", Invoice = new TInvoice { Currency = "XTR", Prices = [] }, Payload = ReadOnlyMemory<byte>.Empty, ProviderData = new TDataJSON { Data = "{}" } }));
        Should.Throw<RpcException>(() => SuggestedPostHelper.ValidateInputMediaOrThrow(new TInputMediaTodo { Todo = new TTodoList { Title = new TTextWithEntities { Text = "t", Entities = [] }, List = [] } }));
        Should.Throw<RpcException>(() => SuggestedPostHelper.ValidateInputMediaOrThrow(new TInputMediaPhoto { Id = new TInputPhotoEmpty(), TtlSeconds = 10 }));

        Should.NotThrow(() => SuggestedPostHelper.ValidateInputMediaOrThrow(new TInputMediaPhoto { Id = new TInputPhotoEmpty() }));
        Should.NotThrow(() => SuggestedPostHelper.ValidateInputMediaOrThrow(new TInputMediaDocument { Id = new TInputDocumentEmpty() }));
    }

    [Fact]
    public void ValidateAndSanitizeForDraft_rejects_non_monoforum_and_strips_flags()
    {
        Should.Throw<RpcException>(() =>
            SuggestedPostHelper.ValidateAndSanitizeForDraft(new TSuggestedPost(), isMonoforum: false));

        var sanitized = SuggestedPostHelper.ValidateAndSanitizeForDraft(
            new TSuggestedPost
            {
                Accepted = true,
                Rejected = true,
                Price = new TStarsAmount { Amount = 15 }
            },
            isMonoforum: true)!;
        sanitized.Accepted.ShouldBeFalse();
        sanitized.Rejected.ShouldBeFalse();
        sanitized.Price.ShouldBeOfType<TStarsAmount>().Amount.ShouldBe(15);
    }

    // =========================================================================
    // 2. Commission Math, Nanostars Carry Folding, & TDLib Transaction Shapes
    // =========================================================================

    [Fact]
    public void CalculateNetProceeds_matches_850_permille_with_nanostars_precision()
    {
        // 5 Stars * 850 / 1000 = 4.25 Stars = 4 Stars + 250_000_000 nanos.
        var (net5, nanos5, perm5) = SuggestedPostHelper.CalculateNetProceeds(ChannelRevenueHelper.StarsCurrency, 5);
        net5.ShouldBe(4);
        nanos5.ShouldBe(250_000_000);
        perm5.ShouldBe(850);

        // 100 Stars * 850 / 1000 = 85 Stars + 0 nanos.
        var (net100, nanos100, _) = SuggestedPostHelper.CalculateNetProceeds(ChannelRevenueHelper.StarsCurrency, 100);
        net100.ShouldBe(85);
        nanos100.ShouldBe(0);

        // 10_000_000 nanoTON * 850 / 1000 = 8_500_000 nanoTON + 0 nanos.
        var (netTon, nanosTon, permTon) = SuggestedPostHelper.CalculateNetProceeds(ChannelRevenueHelper.TonCurrency, 10_000_000);
        netTon.ShouldBe(8_500_000);
        nanosTon.ShouldBe(0);
        permTon.ShouldBe(850);
    }

    [RequiresMongoDbFact]
    public async Task ChannelRevenueHelper_folds_nanostars_and_emits_TDLib_suggested_post_transaction_shape()
    {
        using var mongo = EmbeddedMongoServer.Start();

        // Credit four 5-Star suggested posts (4 * 4.25 = 17.00 Stars exact).
        for (var i = 0; i < 4; i++)
        {
            await ChannelRevenueHelper.CreditAsync(
                mongo.Database,
                BroadcastChannelId,
                ChannelRevenueHelper.StarsCurrency,
                amount: 4,
                sourceUserId: AuthorUserId,
                title: SuggestedPostHelper.TransactionTitle,
                msgId: 100 + i,
                transactionId: $"sp_{i}",
                nanos: 250_000_000,
                paidMessages: 1);
        }

        var (balance, nanos, overall, overallNanos) = await ChannelRevenueHelper.GetBalanceWithNanosAsync(
            mongo.Database, BroadcastChannelId, ChannelRevenueHelper.StarsCurrency);
        balance.ShouldBe(17);
        nanos.ShouldBe(0);
        overall.ShouldBe(17);
        overallNanos.ShouldBe(0);

        var txs = await mongo.Database
            .GetCollection<ChannelRevenueTransactionDocument>(ChannelRevenueHelper.TransactionCollection)
            .Find(d => d.PeerId == BroadcastChannelId && d.Currency == ChannelRevenueHelper.StarsCurrency)
            .ToListAsync();
        txs.Count.ShouldBe(4);

        var tl = ChannelRevenueHelper.ToTl(txs[0]);
        tl.Title.ShouldBe(SuggestedPostHelper.TransactionTitle);
        tl.PaidMessages.ShouldBe(1);
        tl.Peer.ShouldBeOfType<TStarsTransactionPeer>()
            .Peer.ShouldBeOfType<TPeerUser>().UserId.ShouldBe(AuthorUserId);
        var amt = tl.Amount.ShouldBeOfType<TStarsAmount>();
        amt.Amount.ShouldBe(4);
        amt.Nanos.ShouldBe(250_000_000);
    }

    [RequiresMongoDbFact]
    public async Task Payer_Stars_and_TON_transactions_preserve_Title_PaidMessages_and_shared_TransactionId()
    {
        using var mongo = EmbeddedMongoServer.Start();

        var starsTxId = await StarsBalanceHelper.AddTransactionAsync(
            mongo.Database, AuthorUserId, -50,
            peerChannelId: BroadcastChannelId,
            title: SuggestedPostHelper.TransactionTitle,
            paidMessages: 1);
        await StarsBalanceHelper.AddTransactionAsync(
            mongo.Database, AuthorUserId, 50,
            refund: true,
            peerChannelId: BroadcastChannelId,
            title: SuggestedPostHelper.TransactionTitle,
            paidMessages: 1,
            transactionId: starsTxId);

        var starsDocs = await mongo.Database
            .GetCollection<StarsTransactionDocument>("star-transactions")
            .Find(d => d.UserId == AuthorUserId)
            .ToListAsync();
        starsDocs.Count.ShouldBe(2);
        starsDocs.ShouldAllBe(d => d.TransactionId == starsTxId);
        var tlStars = StarsBalanceHelper.ToTl(starsDocs.First(d => d.Refund));
        tlStars.Id.ShouldBe(starsTxId);
        tlStars.Refund.ShouldBeTrue();
        tlStars.Title.ShouldBe(SuggestedPostHelper.TransactionTitle);
        tlStars.PaidMessages.ShouldBe(1);
        tlStars.Peer.ShouldBeOfType<TStarsTransactionPeer>()
            .Peer.ShouldBeOfType<TPeerChannel>().ChannelId.ShouldBe(BroadcastChannelId);

        var tonTxId = await TonBalanceHelper.AddTransactionAsync(
            mongo.Database, AuthorUserId, -10_000_000,
            peerChannelId: BroadcastChannelId,
            title: SuggestedPostHelper.TransactionTitle,
            paidMessages: 1);
        await TonBalanceHelper.AddTransactionAsync(
            mongo.Database, AuthorUserId, 10_000_000,
            refund: true,
            peerChannelId: BroadcastChannelId,
            title: SuggestedPostHelper.TransactionTitle,
            paidMessages: 1,
            transactionId: tonTxId);

        var tonDocs = await mongo.Database
            .GetCollection<TonTransactionDocument>(TonBalanceHelper.TransactionCollection)
            .Find(d => d.UserId == AuthorUserId)
            .ToListAsync();
        tonDocs.Count.ShouldBe(2);
        tonDocs.ShouldAllBe(d => d.TransactionId == tonTxId);
        var tlTon = TonBalanceHelper.ToTl(tonDocs.First(d => d.Refund));
        tlTon.Id.ShouldBe(tonTxId);
        tlTon.Refund.ShouldBeTrue();
        tlTon.Title.ShouldBe(SuggestedPostHelper.TransactionTitle);
        tlTon.PaidMessages.ShouldBe(1);
    }

    // =========================================================================
    // 3. ToggleSuggestedPostApprovalHandler (permissions, escrow, scheduling, counter-proposal)
    // =========================================================================

    [RequiresMongoDbFact]
    public async Task Approval_enforces_directionality_permissions_stale_schedule_and_comment_length()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var fixture = new ApprovalFixture(mongo.Database);

        // User suggestion (sent by AuthorUserId, SendAs = null).
        fixture.AddSuggestion(msgId: 10, senderUserId: AuthorUserId, sendAsChannel: false,
            suggestedPost: new TSuggestedPost());

        // Sender cannot approve or decline own suggestion.
        await Should.ThrowAsync<RpcException>(() => fixture.InvokeAsync(AuthorUserId, msgId: 10, reject: false));
        await Should.ThrowAsync<RpcException>(() => fixture.InvokeAsync(AuthorUserId, msgId: 10, reject: true));

        // Random non-admin cannot approve or decline.
        await Should.ThrowAsync<RpcException>(() => fixture.InvokeAsync(OtherUserId, msgId: 10, reject: false));
        await Should.ThrowAsync<RpcException>(() => fixture.InvokeAsync(OtherUserId, msgId: 10, reject: true));

        // Admin with ManageDirectMessages only CANNOT approve (needs PostMessages), CAN reject.
        await Should.ThrowAsync<RpcException>(() => fixture.InvokeAsync(AdminDmOnlyUserId, msgId: 10, reject: false));

        // Reject comment > 128 chars rejected.
        await Should.ThrowAsync<RpcException>(() =>
            fixture.InvokeAsync(AdminDmOnlyUserId, msgId: 10, reject: true, rejectComment: new string('x', 129)));

        // Reject comment <= 128 chars succeeds for DM-only admin.
        await fixture.InvokeAsync(AdminDmOnlyUserId, msgId: 10, reject: true, rejectComment: "Off topic");
        fixture.PublishedCommands.OfType<UpdateSuggestedPostCommand>().ShouldHaveSingleItem()
            .SuggestedPost.Rejected.ShouldBeTrue();
        var rejectAction = fixture.SentInputs.ShouldHaveSingleItem()
            .MessageAction.ShouldBeOfType<TMessageActionSuggestedPostApproval>();
        rejectAction.Rejected.ShouldBeTrue();
        rejectAction.RejectComment.ShouldBe("Off topic");
        rejectAction.ScheduleDate.ShouldBeNull();

        // Stale schedule_date (< now - 86400) cannot be approved.
        var staleTime = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 90_000;
        fixture.AddSuggestion(msgId: 11, senderUserId: AuthorUserId, sendAsChannel: false,
            suggestedPost: new TSuggestedPost { ScheduleDate = staleTime });
        await Should.ThrowAsync<RpcException>(() => fixture.InvokeAsync(AdminFullUserId, msgId: 11, reject: false));
    }

    [RequiresMongoDbFact]
    public async Task Paid_Stars_low_balance_emits_service_message_leaves_pending_and_allows_retry_after_topup()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var fixture = new ApprovalFixture(mongo.Database);

        fixture.AddSuggestion(msgId: 20, senderUserId: AuthorUserId, sendAsChannel: false,
            suggestedPost: new TSuggestedPost { Price = new TStarsAmount { Amount = 50 } });

        // Author has 10 Stars (< 50): emits balance_too_low, does not debit, does not publish, keeps pending.
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, AuthorUserId, 10);
        await fixture.InvokeAsync(AdminFullUserId, msgId: 20, reject: false);

        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, AuthorUserId)).ShouldBe(10);
        fixture.PublishedCommands.OfType<UpdateSuggestedPostCommand>().ShouldBeEmpty();
        var lowBalInput = fixture.SentInputs.ShouldHaveSingleItem();
        lowBalInput.ToPeer.PeerId.ShouldBe(MonoforumChannelId);
        var lowBalAction = lowBalInput.MessageAction.ShouldBeOfType<TMessageActionSuggestedPostApproval>();
        lowBalAction.BalanceTooLow.ShouldBeTrue();
        lowBalAction.Rejected.ShouldBeFalse();
        lowBalAction.ScheduleDate.ShouldBeNull();

        // Top up to 60 Stars and retry approval: succeeds!
        fixture.ResetCaptures();
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, AuthorUserId, 50);
        await fixture.InvokeAsync(AdminFullUserId, msgId: 20, reject: false);

        // Payer debited by 50 (leaving 10); channel revenue STILL 0 (held in escrow!).
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, AuthorUserId)).ShouldBe(10);
        var (chanBal, _, _, _) = await ChannelRevenueHelper.GetBalanceWithNanosAsync(
            mongo.Database, BroadcastChannelId, ChannelRevenueHelper.StarsCurrency);
        chanBal.ShouldBe(0);

        // Published to broadcast channel with PaidSuggestedPostStars = true + approval service msg in monoforum.
        fixture.SentInputs.Count.ShouldBe(2);
        var broadcastPublish = fixture.SentInputs[0];
        broadcastPublish.ToPeer.PeerId.ShouldBe(BroadcastChannelId);
        broadcastPublish.PaidSuggestedPostStars.ShouldBeTrue();
        broadcastPublish.PaidSuggestedPostTon.ShouldBeFalse();
        broadcastPublish.ScheduleDate.ShouldBeNull();

        var approvalSvc = fixture.SentInputs[1];
        approvalSvc.ToPeer.PeerId.ShouldBe(MonoforumChannelId);
        approvalSvc.SendAs.ShouldBe(BroadcastChannelId.ToChannelPeer());
        var approvalAction = approvalSvc.MessageAction.ShouldBeOfType<TMessageActionSuggestedPostApproval>();
        approvalAction.Rejected.ShouldBeFalse();
        approvalAction.BalanceTooLow.ShouldBeFalse();
        approvalAction.ScheduleDate.ShouldNotBeNull();

        // Original suggestion updated via EventFlow.
        fixture.PublishedCommands.OfType<UpdateSuggestedPostCommand>().ShouldHaveSingleItem()
            .SuggestedPost.Accepted.ShouldBeTrue();

        // Settlement doc recorded in StatusPublished with net 85% (42.5 Stars = 42 + 500_000_000 nanos).
        var col = mongo.Database.GetCollection<SuggestedPostSettlementDocument>(SuggestedPostRefundHelper.SettlementsCollection);
        var settlement = await col.Find(x => x.OriginalMsgId == 20).SingleAsync();
        settlement.Status.ShouldBe(SuggestedPostSettlementDocument.StatusPublished);
        settlement.GrossAmount.ShouldBe(50);
        settlement.NetAmount.ShouldBe(42);
        settlement.NetNanos.ShouldBe(500_000_000);
        settlement.PublishedChannelMsgId.ShouldNotBeNull();
        settlement.SettleAt.ShouldNotBeNull();

        // Double approval fails even if read model weren't refreshed yet (atomic claim in MongoDB).
        await Should.ThrowAsync<RpcException>(() => fixture.InvokeAsync(AdminFullUserId, msgId: 20, reject: false));
    }

    [RequiresMongoDbFact]
    public async Task Scheduled_TON_approval_by_bot_admin_and_channel_counter_proposal_approved_by_user()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var fixture = new ApprovalFixture(mongo.Database);
        var futureDate = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 7200;

        // 1) Bot admin approves user's TON suggestion with a custom future schedule_date.
        await TonBalanceHelper.AddBalanceAsync(mongo.Database, AuthorUserId, 20_000_000);
        fixture.AddSuggestion(msgId: 30, senderUserId: AuthorUserId, sendAsChannel: false,
            suggestedPost: new TSuggestedPost { Price = new TStarsTonAmount { Amount = 10_000_000 } });

        await fixture.InvokeAsync(BotAdminUserId, msgId: 30, reject: false, scheduleDate: futureDate);

        (await TonBalanceHelper.GetBalanceAsync(mongo.Database, AuthorUserId)).ShouldBe(10_000_000);
        var schedInput = fixture.SentInputs[0];
        schedInput.ToPeer.PeerId.ShouldBe(BroadcastChannelId);
        schedInput.ScheduleDate.ShouldBe(futureDate);
        schedInput.PaidSuggestedPostTon.ShouldBeTrue();
        schedInput.IsServerScheduledSuggestedPost.ShouldBeTrue();
        schedInput.ScheduledMessageId.ShouldNotBeNull();

        var col = mongo.Database.GetCollection<SuggestedPostSettlementDocument>(SuggestedPostRefundHelper.SettlementsCollection);
        var schedDoc = await col.Find(x => x.OriginalMsgId == 30).SingleAsync();
        schedDoc.Status.ShouldBe(SuggestedPostSettlementDocument.StatusScheduled);
        schedDoc.ScheduledChannelMsgId.ShouldBe(schedInput.ScheduledMessageId);
        schedDoc.PublishedChannelMsgId.ShouldBeNull();
        schedDoc.SettleAt.ShouldBeNull();

        // 2) Channel counter-proposal (SendAs == BroadcastChannelId): admin cannot approve, topic user approves!
        fixture.ResetCaptures();
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, AuthorUserId, 100);
        fixture.AddSuggestion(msgId: 31, senderUserId: AdminFullUserId, sendAsChannel: true,
            suggestedPost: new TSuggestedPost { Price = new TStarsAmount { Amount = 10 } });

        // Channel admin cannot approve channel's own counter-proposal.
        await Should.ThrowAsync<RpcException>(() => fixture.InvokeAsync(AdminFullUserId, msgId: 31, reject: false));
        await Should.ThrowAsync<RpcException>(() => fixture.InvokeAsync(CreatorUserId, msgId: 31, reject: false));

        // Topic owner approves -> topic owner pays 10 Stars, published to broadcast channel as channel admin!
        await fixture.InvokeAsync(AuthorUserId, msgId: 31, reject: false);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, AuthorUserId)).ShouldBe(90);
        var counterPublish = fixture.SentInputs[0];
        counterPublish.ToPeer.PeerId.ShouldBe(BroadcastChannelId);
        counterPublish.SenderUserId.ShouldBe(AdminFullUserId); // published as channel admin, NOT topic user!
        counterPublish.PaidSuggestedPostStars.ShouldBeTrue();
        var counterSvc = fixture.SentInputs[1];
        counterSvc.SendAs.ShouldBeNull(); // user-initiated approval
    }

    // =========================================================================
    // 4. Scheduled Flush, Early Delete Refunds, & Settlement Worker
    // =========================================================================

    [RequiresMongoDbFact]
    public async Task Scheduled_flush_transitions_escrow_to_published_and_starts_age_min_timer()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var schedCol = mongo.Database.GetCollection<ScheduledMessageDocument>("scheduled_messages");
        var settleCol = mongo.Database.GetCollection<SuggestedPostSettlementDocument>(SuggestedPostRefundHelper.SettlementsCollection);

        var schedItem = new MessageItem(
            new Peer(PeerType.Channel, BroadcastChannelId),
            new Peer(PeerType.Channel, BroadcastChannelId),
            new Peer(PeerType.User, CreatorUserId),
            CreatorUserId,
            MessageId: 400,
            Message: "Scheduled paid post",
            Date: 1_700_000_000,
            RandomId: 12345L,
            IsOut: true,
            Post: true,
            PaidSuggestedPostStars: true);
        var schedDoc = new ScheduledMessageDocument
        {
            Id = ScheduledMessageStore.BuildDocumentId(BroadcastChannelId, 400),
            OwnerPeerId = BroadcastChannelId,
            PeerType = PeerType.Channel.ToString(),
            PeerId = BroadcastChannelId,
            SenderUserId = CreatorUserId,
            ScheduledMessageId = 400,
            ScheduleDate = 1_700_000_000,
            RandomId = 12345L,
            Layer = 222,
            Item = schedItem
        };
        await schedCol.InsertOneAsync(schedDoc);

        await settleCol.InsertOneAsync(new SuggestedPostSettlementDocument
        {
            Id = SuggestedPostSettlementDocument.BuildId(MonoforumChannelId, 40),
            MonoforumChannelId = MonoforumChannelId,
            BroadcastChannelId = BroadcastChannelId,
            OriginalMsgId = 40,
            ScheduledChannelMsgId = 400,
            AuthorUserId = AuthorUserId,
            ApproverUserId = CreatorUserId,
            PublisherUserId = CreatorUserId,
            Currency = ChannelRevenueHelper.StarsCurrency,
            GrossAmount = 20,
            NetAmount = 17,
            NetNanos = 0,
            CommissionPermille = 850,
            TransactionId = "sp_sched_40",
            AgeMinSeconds = SuggestedPostHelper.AgeMinSeconds,
            Status = SuggestedPostSettlementDocument.StatusScheduled,
            ApprovedAt = 1_700_000_000
        });

        var sentInputs = new List<SendMessageInput>();
        var messageAppService = new Mock<IMessageAppService>();
        messageAppService.Setup(x => x.SendMessageAsync(It.IsAny<List<SendMessageInput>>()))
            .Callback<List<SendMessageInput>>(inputs => sentInputs.AddRange(inputs))
            .Returns(Task.CompletedTask);

        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(x => x.ToPeer(It.IsAny<Peer>()))
            .Returns<Peer>(p => new TPeerChannel { ChannelId = p.PeerId });
        var converter = new Mock<IMessageConverterService>();
        var channelAppService = CreateChannelAppServiceMock();
        var store = new ScheduledMessageStore(mongo.Database, converter.Object, channelAppService.Object, null!, null!,
            peerHelper.Object, null!, null!);
        var idGen = new Mock<IIdGenerator>();
        idGen.Setup(x => x.NextIdAsync(It.IsAny<IdType>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(777);
        var dispatcher = new ScheduledMessageDispatcher(
            store, messageAppService.Object, idGen.Object,
            Mock.Of<IObjectMessageSender>(), Mock.Of<IPaidMediaService>(),
            mongo.Database, NullLogger<ScheduledMessageDispatcher>.Instance);

        await dispatcher.FlushAsync([schedDoc]);

        var sent = sentInputs.ShouldHaveSingleItem();
        sent.MessageId.ShouldBe(777);
        sent.FromScheduled.ShouldBeTrue();
        sent.PaidSuggestedPostStars.ShouldBeTrue();

        var updated = await settleCol.Find(x => x.Id == SuggestedPostSettlementDocument.BuildId(MonoforumChannelId, 40)).SingleAsync();
        updated.Status.ShouldBe(SuggestedPostSettlementDocument.StatusPublished);
        updated.PublishedChannelMsgId.ShouldBe(777);
        updated.PublishedAt.ShouldNotBeNull();
        updated.SettleAt.ShouldBe(updated.PublishedAt!.Value + SuggestedPostHelper.AgeMinSeconds);
    }

    [RequiresMongoDbFact]
    public async Task Early_delete_of_scheduled_or_published_post_refunds_100_percent_and_settled_post_does_not()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var settleCol = mongo.Database.GetCollection<SuggestedPostSettlementDocument>(SuggestedPostRefundHelper.SettlementsCollection);
        var sentInputs = new List<SendMessageInput>();
        var messageAppService = new Mock<IMessageAppService>();
        messageAppService.Setup(x => x.SendMessageAsync(It.IsAny<List<SendMessageInput>>()))
            .Callback<List<SendMessageInput>>(inputs => sentInputs.AddRange(inputs))
            .Returns(Task.CompletedTask);

        // Original suggestion #50 exists; original suggestion #51 was deleted.
        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor.Setup(x => x.ProcessAsync(It.IsAny<GetMessageByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GetMessageByIdQuery q, CancellationToken _) =>
                q.Id == MessageId.Create(MonoforumChannelId, 50).Value ? CreateMessageReadModel(50) : null);

        // 1) Scheduled TON post deleted -> full 10_000_000 TON refund, shared TransactionId, SendAs = broadcast channel.
        await settleCol.InsertOneAsync(new SuggestedPostSettlementDocument
        {
            Id = SuggestedPostSettlementDocument.BuildId(MonoforumChannelId, 50),
            MonoforumChannelId = MonoforumChannelId,
            BroadcastChannelId = BroadcastChannelId,
            OriginalMsgId = 50,
            ScheduledChannelMsgId = 500,
            AuthorUserId = AuthorUserId,
            ApproverUserId = CreatorUserId,
            PublisherUserId = CreatorUserId,
            Currency = ChannelRevenueHelper.TonCurrency,
            GrossAmount = 10_000_000,
            NetAmount = 8_500_000,
            TransactionId = "sp_ton_50",
            Status = SuggestedPostSettlementDocument.StatusScheduled,
            ApprovedAt = 1_700_000_000
        });

        await SuggestedPostRefundHelper.TryRefundOnScheduledDeleteAsync(
            mongo.Database, messageAppService.Object, queryProcessor.Object,
            BroadcastChannelId, [500], actorUserId: CreatorUserId);

        (await TonBalanceHelper.GetBalanceAsync(mongo.Database, AuthorUserId)).ShouldBe(10_000_000);
        var tonTx = (await mongo.Database
                .GetCollection<TonTransactionDocument>(TonBalanceHelper.TransactionCollection)
                .Find(d => d.UserId == AuthorUserId)
                .ToListAsync())
            .ShouldHaveSingleItem();
        tonTx.Refund.ShouldBeTrue();
        tonTx.TransactionId.ShouldBe("sp_ton_50");
        tonTx.Title.ShouldBe(SuggestedPostHelper.TransactionTitle);
        tonTx.PaidMessages.ShouldBe(1);

        var refundMsg = sentInputs.ShouldHaveSingleItem();
        refundMsg.SendAs.ShouldBe(BroadcastChannelId.ToChannelPeer());
        refundMsg.InputReplyTo.ShouldBeOfType<TInputReplyToMessage>().ReplyToMsgId.ShouldBe(50);
        refundMsg.MessageAction.ShouldBeOfType<TMessageActionSuggestedPostRefund>().PayerInitiated.ShouldBeFalse();

        // 2) Published Stars post deleted when original suggestion #51 was already deleted -> omits reply_to!
        sentInputs.Clear();
        await settleCol.InsertOneAsync(new SuggestedPostSettlementDocument
        {
            Id = SuggestedPostSettlementDocument.BuildId(MonoforumChannelId, 51),
            MonoforumChannelId = MonoforumChannelId,
            BroadcastChannelId = BroadcastChannelId,
            OriginalMsgId = 51,
            PublishedChannelMsgId = 501,
            AuthorUserId = AuthorUserId,
            ApproverUserId = CreatorUserId,
            PublisherUserId = CreatorUserId,
            Currency = ChannelRevenueHelper.StarsCurrency,
            GrossAmount = 25,
            NetAmount = 21,
            NetNanos = 250_000_000,
            TransactionId = "sp_stars_51",
            Status = SuggestedPostSettlementDocument.StatusPublished,
            SettleAt = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600,
            ApprovedAt = 1_700_000_000
        });

        await SuggestedPostRefundHelper.TryRefundOnPublishedDeleteAsync(
            mongo.Database, messageAppService.Object, queryProcessor.Object,
            BroadcastChannelId, [501], actorUserId: AuthorUserId, payerInitiated: true);

        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, AuthorUserId)).ShouldBe(25);
        var refundMsg2 = sentInputs.ShouldHaveSingleItem();
        refundMsg2.SendAs.ShouldBeNull(); // payerInitiated == true
        refundMsg2.InputReplyTo.ShouldBeNull(); // original suggestion #51 missing
        refundMsg2.MessageAction.ShouldBeOfType<TMessageActionSuggestedPostRefund>().PayerInitiated.ShouldBeTrue();

        // 3) Already settled post deleted -> NO refund!
        sentInputs.Clear();
        await settleCol.InsertOneAsync(new SuggestedPostSettlementDocument
        {
            Id = SuggestedPostSettlementDocument.BuildId(MonoforumChannelId, 52),
            MonoforumChannelId = MonoforumChannelId,
            BroadcastChannelId = BroadcastChannelId,
            OriginalMsgId = 52,
            PublishedChannelMsgId = 502,
            AuthorUserId = AuthorUserId,
            ApproverUserId = CreatorUserId,
            PublisherUserId = CreatorUserId,
            Currency = ChannelRevenueHelper.StarsCurrency,
            GrossAmount = 25,
            Status = SuggestedPostSettlementDocument.StatusSuccess,
            ApprovedAt = 1_700_000_000
        });
        await SuggestedPostRefundHelper.TryRefundOnPublishedDeleteAsync(
            mongo.Database, messageAppService.Object, queryProcessor.Object,
            BroadcastChannelId, [502], actorUserId: CreatorUserId);

        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, AuthorUserId)).ShouldBe(25);
        sentInputs.ShouldBeEmpty();
    }

    [RequiresMongoDbFact]
    public async Task SettlementProcessor_credits_net_stars_with_nanos_and_refunds_if_post_missing()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var settleCol = mongo.Database.GetCollection<SuggestedPostSettlementDocument>(SuggestedPostRefundHelper.SettlementsCollection);
        var past = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 10;

        // Post 601 exists -> should settle 4 Stars + 250_000_000 nanos.
        await settleCol.InsertOneAsync(new SuggestedPostSettlementDocument
        {
            Id = SuggestedPostSettlementDocument.BuildId(MonoforumChannelId, 60),
            MonoforumChannelId = MonoforumChannelId,
            BroadcastChannelId = BroadcastChannelId,
            OriginalMsgId = 60,
            PublishedChannelMsgId = 601,
            AuthorUserId = AuthorUserId,
            ApproverUserId = CreatorUserId,
            PublisherUserId = CreatorUserId,
            Currency = ChannelRevenueHelper.StarsCurrency,
            GrossAmount = 5,
            NetAmount = 4,
            NetNanos = 250_000_000,
            CommissionPermille = 850,
            TransactionId = "sp_settle_60",
            Status = SuggestedPostSettlementDocument.StatusPublished,
            PublishedAt = past - 86400,
            SettleAt = past,
            ApprovedAt = past - 86400
        });

        // Post 602 is missing -> fallback refund 15 Stars to payer!
        await settleCol.InsertOneAsync(new SuggestedPostSettlementDocument
        {
            Id = SuggestedPostSettlementDocument.BuildId(MonoforumChannelId, 61),
            MonoforumChannelId = MonoforumChannelId,
            BroadcastChannelId = BroadcastChannelId,
            OriginalMsgId = 61,
            PublishedChannelMsgId = 602,
            AuthorUserId = AuthorUserId,
            ApproverUserId = CreatorUserId,
            PublisherUserId = CreatorUserId,
            Currency = ChannelRevenueHelper.StarsCurrency,
            GrossAmount = 15,
            NetAmount = 12,
            NetNanos = 750_000_000,
            TransactionId = "sp_missing_61",
            Status = SuggestedPostSettlementDocument.StatusPublished,
            PublishedAt = past - 86400,
            SettleAt = past,
            ApprovedAt = past - 86400
        });

        var sentInputs = new List<SendMessageInput>();
        var messageAppService = new Mock<IMessageAppService>();
        messageAppService.Setup(x => x.SendMessageAsync(It.IsAny<List<SendMessageInput>>()))
            .Callback<List<SendMessageInput>>(inputs => sentInputs.AddRange(inputs))
            .Returns(Task.CompletedTask);

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor.Setup(x => x.ProcessAsync(It.IsAny<GetMessageByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GetMessageByIdQuery q, CancellationToken _) =>
            {
                if (q.Id == MessageId.Create(BroadcastChannelId, 601).Value) return CreateMessageReadModel(601);
                if (q.Id == MessageId.Create(MonoforumChannelId, 60).Value) return CreateMessageReadModel(60);
                if (q.Id == MessageId.Create(MonoforumChannelId, 61).Value) return CreateMessageReadModel(61);
                return null;
            });

        var channelAppService = CreateChannelAppServiceMock();
        var processor = new SuggestedPostSettlementProcessor(
            mongo.Database,
            messageAppService.Object,
            queryProcessor.Object,
            channelAppService.Object,
            Mock.Of<IObjectMessageSender>(),
            NullLogger<SuggestedPostSettlementProcessor>.Instance);

        var count = await processor.ProcessOnceAsync();
        count.ShouldBe(1);

        // Channel credited with 4 Stars + 250_000_000 nanos.
        var (bal, nanos, _, _) = await ChannelRevenueHelper.GetBalanceWithNanosAsync(
            mongo.Database, BroadcastChannelId, ChannelRevenueHelper.StarsCurrency);
        bal.ShouldBe(4);
        nanos.ShouldBe(250_000_000);

        // Success service message emitted from broadcast channel with net price.
        var successMsg = sentInputs.Single(x => x.MessageAction is TMessageActionSuggestedPostSuccess);
        successMsg.SendAs.ShouldBe(BroadcastChannelId.ToChannelPeer());
        var successAction = successMsg.MessageAction.ShouldBeOfType<TMessageActionSuggestedPostSuccess>();
        var netAmt = successAction.Price.ShouldBeOfType<TStarsAmount>();
        netAmt.Amount.ShouldBe(4);
        netAmt.Nanos.ShouldBe(250_000_000);

        // Missing post 602 refunded 15 Stars to payer and marked refunded.
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, AuthorUserId)).ShouldBe(15);
        (await settleCol.Find(x => x.Id == SuggestedPostSettlementDocument.BuildId(MonoforumChannelId, 60)).SingleAsync())
            .Status.ShouldBe(SuggestedPostSettlementDocument.StatusSuccess);
        (await settleCol.Find(x => x.Id == SuggestedPostSettlementDocument.BuildId(MonoforumChannelId, 61)).SingleAsync())
            .Status.ShouldBe(SuggestedPostSettlementDocument.StatusRefunded);
    }

    // =========================================================================
    // 5. EditMessageHandler & SendScheduledMessagesHandler Guards
    // =========================================================================

    [Fact]
    public async Task EditMessageHandler_blocks_published_paid_suggested_post_and_finalized_suggestions()
    {
        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(x => x.GetPeer(It.IsAny<IInputPeer>(), It.IsAny<long>()))
            .Returns<IInputPeer, long>((p, _) => new Peer(PeerType.Channel, ((TInputPeerChannel)p).ChannelId));

        var urlAuth = new Mock<MyTelegram.Messenger.Services.Bots.IUrlAuthService>();
        urlAuth.Setup(x => x.NormalizeAsync(It.IsAny<long>(), It.IsAny<IReplyMarkup?>()))
            .ReturnsAsync((long _, IReplyMarkup? r) => r);

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor.Setup(x => x.ProcessAsync(It.Is<GetMessageByIdQuery>(q => q.Id == MessageId.Create(BroadcastChannelId, 701).Value), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateMessageReadModel(701, paidSuggestedPostStars: true));
        queryProcessor.Setup(x => x.ProcessAsync(It.Is<GetMessageByIdQuery>(q => q.Id == MessageId.Create(MonoforumChannelId, 702).Value), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateMessageReadModel(702, suggestedPost: new TSuggestedPost { Accepted = true }));
        queryProcessor.Setup(x => x.ProcessAsync(It.Is<GetMessageByIdQuery>(q => q.Id == MessageId.Create(MonoforumChannelId, 703).Value), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateMessageReadModel(703, suggestedPost: new TSuggestedPost { Rejected = true }));

        var scheduledStore = new Mock<IScheduledMessageStore>();
        scheduledStore.Setup(x => x.CheckQueueAccessAsync(It.IsAny<Peer>(), It.IsAny<long>()))
            .ReturnsAsync(true);
        scheduledStore.Setup(x => x.GetQueueAsync(It.IsAny<Peer>(), It.IsAny<long>(), true, It.IsAny<IReadOnlyList<int>?>()))
            .ReturnsAsync([
                new ScheduledMessageDocument
                {
                    Id = ScheduledMessageStore.BuildDocumentId(BroadcastChannelId, 704),
                    OwnerPeerId = BroadcastChannelId,
                    PeerType = PeerType.Channel.ToString(),
                    PeerId = BroadcastChannelId,
                    SenderUserId = CreatorUserId,
                    ScheduledMessageId = 704,
                    ScheduleDate = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600,
                    Layer = 222,
                    Item = new MessageItem(
                        new Peer(PeerType.Channel, BroadcastChannelId),
                        new Peer(PeerType.Channel, BroadcastChannelId),
                        new Peer(PeerType.User, CreatorUserId),
                        CreatorUserId,
                        704, "sched", 1_700_000_000, 1L, true,
                        Post: true, PaidSuggestedPostTon: true)
                }
            ]);

        var options = Mock.Of<IOptionsMonitor<MyTelegramMessengerServerOptions>>(o => o.CurrentValue == new MyTelegramMessengerServerOptions());
        var handler = new EditMessageHandler(
            Mock.Of<IMediaHelper>(), Mock.Of<ICommandBus>(), peerHelper.Object,
            Mock.Of<IMessageAppService>(), Mock.Of<IDataEncryptionHelper>(),
            Mock.Of<IChannelAdminRightsChecker>(), options, queryProcessor.Object,
            Mock.Of<IMongoDatabase>(), Mock.Of<IObjectMessageSender>(),
            Mock.Of<IMessageConverterService>(), scheduledStore.Object,
            Mock.Of<IScheduledMessageDispatcher>(), Mock.Of<IGeoProximityAlertService>(),
            Mock.Of<IUserAppService>(), Mock.Of<IMessageEncryptionHelper>(),
            Mock.Of<IPremiumLimitGuard>(), urlAuth.Object, Mock.Of<IPaidMediaService>());

        var input = CreateRequestInput(CreatorUserId);

        // Published paid suggested post cannot be edited.
        await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(input, new RequestEditMessage
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastChannelId },
            Id = 701,
            Message = "tampered"
        }));

        // Accepted suggestion cannot be edited.
        await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(input, new RequestEditMessage
        {
            Peer = new TInputPeerChannel { ChannelId = MonoforumChannelId },
            Id = 702,
            Message = "tampered"
        }));

        // Rejected suggestion cannot be edited.
        await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(input, new RequestEditMessage
        {
            Peer = new TInputPeerChannel { ChannelId = MonoforumChannelId },
            Id = 703,
            Message = "tampered"
        }));

        // Scheduled paid suggested post cannot be edited or rescheduled.
        await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(input, new RequestEditMessage
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastChannelId },
            Id = 704,
            Message = "tampered",
            ScheduleDate = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 7200
        }));
    }

    [Fact]
    public async Task SendScheduledMessagesHandler_rejects_forcing_paid_suggested_post()
    {
        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(x => x.GetPeer(It.IsAny<IInputPeer>(), It.IsAny<long>()))
            .Returns(new Peer(PeerType.Channel, BroadcastChannelId));

        var store = new Mock<IScheduledMessageStore>();
        store.Setup(x => x.CheckQueueAccessAsync(It.IsAny<Peer>(), CreatorUserId)).ReturnsAsync(true);
        store.Setup(x => x.GetQueueAsync(It.IsAny<Peer>(), CreatorUserId, true, It.IsAny<IReadOnlyList<int>?>()))
            .ReturnsAsync([
                new ScheduledMessageDocument
                {
                    Id = ScheduledMessageStore.BuildDocumentId(BroadcastChannelId, 801),
                    OwnerPeerId = BroadcastChannelId,
                    PeerType = PeerType.Channel.ToString(),
                    PeerId = BroadcastChannelId,
                    SenderUserId = CreatorUserId,
                    ScheduledMessageId = 801,
                    ScheduleDate = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600,
                    Layer = 222,
                    Item = new MessageItem(
                        new Peer(PeerType.Channel, BroadcastChannelId),
                        new Peer(PeerType.Channel, BroadcastChannelId),
                        new Peer(PeerType.User, CreatorUserId),
                        CreatorUserId,
                        801, "paid", 1_700_000_000, 1L, true,
                        Post: true, PaidSuggestedPostStars: true)
                }
            ]);

        var handler = new SendScheduledMessagesHandler(peerHelper.Object, store.Object, Mock.Of<IScheduledMessageDispatcher>(), Mock.Of<MyTelegram.Messenger.Services.Caching.IBlockCacheAppService>());

        await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateRequestInput(CreatorUserId),
            new RequestSendScheduledMessages
            {
                Peer = new TInputPeerChannel { ChannelId = BroadcastChannelId },
                Id = [801]
            }));
    }

    // =========================================================================
    // 6. Mappers, Out Computation, & Monoforum Topic Isolation
    // =========================================================================

    [Fact]
    public void MessageMapper_MessageItem_preserves_SuggestedPost_PaidFlags_and_FromScheduled()
    {
        var mapper = new MessageMapper();
        var sp = new TSuggestedPost { Price = new TStarsAmount { Amount = 12 }, Accepted = true };
        var item = new MessageItem(
            new Peer(PeerType.Channel, BroadcastChannelId),
            new Peer(PeerType.Channel, BroadcastChannelId),
            new Peer(PeerType.User, CreatorUserId),
            CreatorUserId,
            MessageId: 900,
            Message: "hello",
            Date: 1_700_000_000,
            RandomId: 1L,
            IsOut: true,
            Post: true,
            FromScheduled: true,
            SuggestedPost: sp,
            PaidSuggestedPostStars: true,
            PaidSuggestedPostTon: false);

        var mapped = mapper.Map(item);
        mapped.SuggestedPost.ShouldBeSameAs(sp);
        mapped.PaidSuggestedPostStars.ShouldBeTrue();
        mapped.PaidSuggestedPostTon.ShouldBeFalse();
        mapped.FromScheduled.ShouldBeTrue();
    }

    [RequiresMongoDbFact]
    public void MessageConverterService_computes_Out_true_for_channel_admins_and_false_for_topic_owner()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var mapper = new MessageMapper();
        var msgConverter = new Mock<IMessageConverter>();
        msgConverter.Setup(x => x.ToMessage(It.IsAny<MessageItem>()))
            .Returns<MessageItem>(it => mapper.Map(it));

        var msgLayered = new Mock<ILayeredService<IMessageConverter>>();
        msgLayered.Setup(x => x.GetConverter(It.IsAny<int>())).Returns(msgConverter.Object);

        var options = Mock.Of<IOptionsMonitor<MyTelegramMessengerServerOptions>>(o => o.CurrentValue == new MyTelegramMessengerServerOptions());
        var svc = new MessageConverterService(
            Mock.Of<IMessageMediaResponseService>(),
            msgLayered.Object,
            Mock.Of<ILayeredService<IMessageServiceConverter>>(),
            Mock.Of<ILayeredService<IMessageFwdHeaderConverter>>(),
            Mock.Of<ILayeredService<IPollConverter>>(),
            Mock.Of<IDataEncryptionHelper>(),
            options,
            mongo.Database,
            NullLogger<MessageConverterService>.Instance);

        // Counter-proposal sent by CreatorUserId on behalf of BroadcastChannelId in AuthorUserId's topic.
        var counterItem = new MessageItem(
            new Peer(PeerType.Channel, MonoforumChannelId),
            new Peer(PeerType.Channel, MonoforumChannelId),
            new Peer(PeerType.User, CreatorUserId),
            CreatorUserId,
            MessageId: 910,
            Message: "channel counter offer",
            Date: 1_700_000_000,
            RandomId: 1L,
            IsOut: true,
            SendAs: BroadcastChannelId.ToChannelPeer(),
            SavedPeerId: AuthorUserId.ToUserPeer());

        // Another channel admin (AdminFullUserId != AuthorUserId) sees Out = true!
        svc.ToMessage(AdminFullUserId, counterItem).ShouldBeOfType<TMessage>().Out.ShouldBeTrue();
        // The topic owner (AuthorUserId) sees Out = false!
        svc.ToMessage(AuthorUserId, counterItem).ShouldBeOfType<TMessage>().Out.ShouldBeFalse();
    }

    [Fact]
    public async Task MonoforumAccessHelper_isolates_topic_writes_and_computes_private_topic_audience()
    {
        var monoforum = CreateMonoforumChannel();
        var channelAppService = CreateChannelAppServiceMock();

        // Non-admin trying to write into another user's topic is blocked.
        await Should.ThrowAsync<RpcException>(() =>
            MonoforumAccessHelper.EnsureCanWriteTopicAsync(
                monoforum, AuthorUserId.ToUserPeer(), OtherUserId, channelAppService.Object));

        // Topic owner writing to own topic is allowed.
        await Should.NotThrowAsync(() =>
            MonoforumAccessHelper.EnsureCanWriteTopicAsync(
                monoforum, AuthorUserId.ToUserPeer(), AuthorUserId, channelAppService.Object));

        // Admin with ManageDirectMessages writing to AuthorUserId's topic is allowed.
        await Should.NotThrowAsync(() =>
            MonoforumAccessHelper.EnsureCanWriteTopicAsync(
                monoforum, AuthorUserId.ToUserPeer(), AdminDmOnlyUserId, channelAppService.Object));

        // Audience contains ONLY topic owner + creator + admins with ManageDirectMessages (never OtherUserId).
        var audience = await MonoforumAccessHelper.GetTopicAudienceUserIdsAsync(
            monoforum, AuthorUserId, channelAppService.Object);
        audience.ShouldContain(AuthorUserId);
        audience.ShouldContain(CreatorUserId);
        audience.ShouldContain(AdminDmOnlyUserId);
        audience.ShouldContain(AdminFullUserId);
        audience.ShouldContain(BotAdminUserId);
        audience.ShouldNotContain(OtherUserId);
    }

    [Fact]
    public async Task SuggestedPostDomainEventHandler_allocates_real_channel_pts_and_pushes_strictly_to_topic_audience()
    {
        var pushedTargets = new List<(Peer Peer, IUpdates Updates, int Pts)>();
        var objectMessageSender = new Mock<IObjectMessageSender>();
        objectMessageSender.Setup(x => x.PushMessageToPeerAsync(
                It.IsAny<Peer>(), It.IsAny<IObject>(),
                It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(),
                It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()))
            .Callback<Peer, IObject, long?, long?, long?, long?, int, int?, long, PushData?, List<long>?>(
                (peer, obj, _, _, _, _, pts, _, _, _, _) => pushedTargets.Add((peer, (IUpdates)obj, pts)))
            .Returns(Task.CompletedTask);

        var idGenerator = new Mock<IIdGenerator>();
        idGenerator.Setup(x => x.NextIdAsync(IdType.Pts, MonoforumChannelId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);
        idGenerator.Setup(x => x.NextLongIdAsync(It.IsAny<IdType>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(9999L);

        var ptsHelper = new Mock<IPtsHelper>();
        ptsHelper.Setup(x => x.IncrementPtsAsync(MonoforumChannelId, 42, 1, 0, 0)).ReturnsAsync(42);

        var chatConverter = new Mock<IChatConverterService>();
        chatConverter.Setup(x => x.ToChannel(
                It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<IChannelReadModel>(),
                It.IsAny<IPhotoReadModel?>(), It.IsAny<IChannelMemberReadModel?>(), It.IsAny<bool>(), It.IsAny<int>()))
            .Returns<IRequestWithAccessHashKeyId, IChannelReadModel, IPhotoReadModel?, IChannelMemberReadModel?, bool, int>(
                (_, ch, _, _, _, _) => new TChannel { Id = ch.ChannelId, Title = ch.Title });

        var messageConverter = new Mock<IMessageConverterService>();
        messageConverter.Setup(x => x.ToMessage(It.IsAny<long>(), It.IsAny<MessageItem>(), It.IsAny<List<long>?>(), It.IsAny<bool>(), It.IsAny<int>()))
            .Returns<long, MessageItem, List<long>?, bool, int>((_, it, _, _, _) =>
                new TMessage { Id = it.MessageId, PeerId = new TPeerChannel { ChannelId = it.ToPeer.PeerId }, SuggestedPost = it.SuggestedPost });

        var handler = new SuggestedPostDomainEventHandler(
            objectMessageSender.Object,
            Mock.Of<ICommandBus>(),
            idGenerator.Object,
            Mock.Of<IAckCacheService>(),
            ptsHelper.Object,
            CreateChannelAppServiceMock().Object,
            chatConverter.Object,
            Mock.Of<IPhotoAppService>(),
            Mock.Of<IUserConverterService>(),
            messageConverter.Object);

        var origItem = new MessageItem(
            new Peer(PeerType.Channel, MonoforumChannelId),
            new Peer(PeerType.Channel, MonoforumChannelId),
            new Peer(PeerType.User, AuthorUserId),
            AuthorUserId,
            MessageId: 5,
            Message: "test",
            Date: 1_700_000_000,
            RandomId: 1L,
            IsOut: true,
            SavedPeerId: AuthorUserId.ToUserPeer());
        var updatedSp = new TSuggestedPost { Rejected = true };
        var domainEvent = new Mock<IDomainEvent<MessageAggregate, MessageId, MessageSuggestedPostUpdatedEvent>>();
        domainEvent.SetupGet(x => x.AggregateEvent)
            .Returns(new MessageSuggestedPostUpdatedEvent(RequestInfo.Empty, origItem, updatedSp));

        await handler.HandleAsync(domainEvent.Object, CancellationToken.None);

        // Must allocate real channel pts via IdGenerator (42), never hardcoded 1.
        ptsHelper.Verify(x => x.IncrementPtsAsync(MonoforumChannelId, 42, 1, 0, 0), Times.Once);

        // Must push to every topic audience member (not OtherUserId), with channel Pts = 42 in the update
        // and user wrapper Pts = 0 so user pts is not clobbered.
        pushedTargets.Select(t => t.Peer.PeerId).ShouldContain(AuthorUserId);
        pushedTargets.Select(t => t.Peer.PeerId).ShouldContain(CreatorUserId);
        pushedTargets.Select(t => t.Peer.PeerId).ShouldNotContain(OtherUserId);
        pushedTargets.ShouldAllBe(t => t.Pts == 0);
        foreach (var (_, updates, _) in pushedTargets)
        {
            var edit = ((TUpdates)updates).Updates.Single().ShouldBeOfType<TUpdateEditChannelMessage>();
            edit.Pts.ShouldBe(42);
            edit.Message.ShouldBeOfType<TMessage>().SuggestedPost!.Rejected.ShouldBeTrue();
        }
    }

    // =========================================================================
    // Test helpers & fixtures
    // =========================================================================

    private static Mock<IChannelAppService> CreateChannelAppServiceMock()
    {
        var monoforum = CreateMonoforumChannel();
        var broadcast = CreateBroadcastChannel();
        var mock = new Mock<IChannelAppService>();
        mock.Setup(x => x.GetAsync(MonoforumChannelId)).ReturnsAsync(monoforum);
        mock.Setup(x => x.GetAsync((long?)MonoforumChannelId)).ReturnsAsync(monoforum);
        mock.Setup(x => x.GetAsync(BroadcastChannelId)).ReturnsAsync(broadcast);
        mock.Setup(x => x.GetAsync((long?)BroadcastChannelId)).ReturnsAsync(broadcast);
        return mock;
    }

    private static IChannelReadModel CreateBroadcastChannel(bool broadcastMessagesAllowed = true)
    {
        var admins = new List<ChatAdmin>
        {
            new(promotedBy: CreatorUserId, canEdit: true, userId: AdminDmOnlyUserId,
                adminRights: new ChatAdminRights { ManageDirectMessages = true, PostMessages = false }, rank: "DM"),
            new(promotedBy: CreatorUserId, canEdit: true, userId: AdminFullUserId,
                adminRights: new ChatAdminRights { ManageDirectMessages = true, PostMessages = true }, rank: "Full"),
            new(promotedBy: CreatorUserId, canEdit: true, userId: BotAdminUserId,
                adminRights: new ChatAdminRights { ManageDirectMessages = true, PostMessages = true }, rank: "Bot")
        };

        var mock = new Mock<IChannelReadModel>();
        mock.SetupGet(x => x.ChannelId).Returns(BroadcastChannelId);
        mock.SetupGet(x => x.CreatorId).Returns(CreatorUserId);
        mock.SetupGet(x => x.Broadcast).Returns(true);
        mock.SetupGet(x => x.IsMonoforum).Returns(false);
        mock.SetupGet(x => x.BroadcastMessagesAllowed).Returns(broadcastMessagesAllowed);
        mock.SetupGet(x => x.LinkedMonoforumId).Returns(broadcastMessagesAllowed ? MonoforumChannelId : null);
        mock.SetupGet(x => x.AdminList).Returns(admins);
        mock.SetupGet(x => x.Title).Returns("Test Broadcast");
        return mock.Object;
    }

    private static IChannelReadModel CreateMonoforumChannel()
    {
        var mock = new Mock<IChannelReadModel>();
        mock.SetupGet(x => x.ChannelId).Returns(MonoforumChannelId);
        mock.SetupGet(x => x.CreatorId).Returns(CreatorUserId);
        mock.SetupGet(x => x.Broadcast).Returns(false);
        mock.SetupGet(x => x.IsMonoforum).Returns(true);
        mock.SetupGet(x => x.LinkedMonoforumId).Returns(BroadcastChannelId);
        mock.SetupGet(x => x.AdminList).Returns(new List<ChatAdmin>());
        mock.SetupGet(x => x.Title).Returns("Test Broadcast");
        return mock.Object;
    }

    private static IMessageReadModel CreateMessageReadModel(
        int msgId,
        long ownerPeerId = MonoforumChannelId,
        long senderUserId = AuthorUserId,
        bool sendAsChannel = false,
        ISuggestedPost? suggestedPost = null,
        bool paidSuggestedPostStars = false,
        bool paidSuggestedPostTon = false)
    {
        var mock = new Mock<IMessageReadModel>();
        mock.SetupGet(x => x.MessageId).Returns(msgId);
        mock.SetupGet(x => x.OwnerPeerId).Returns(ownerPeerId);
        mock.SetupGet(x => x.ToPeerId).Returns(ownerPeerId);
        mock.SetupGet(x => x.ToPeerType).Returns(PeerType.Channel);
        mock.SetupGet(x => x.SenderUserId).Returns(senderUserId);
        mock.SetupGet(x => x.Message).Returns($"Suggested text #{msgId}");
        mock.SetupGet(x => x.SendAs).Returns(sendAsChannel ? BroadcastChannelId.ToChannelPeer() : null);
        mock.SetupGet(x => x.SavedPeerId).Returns(AuthorUserId.ToUserPeer());
        mock.SetupGet(x => x.SuggestedPost).Returns(suggestedPost);
        mock.SetupGet(x => x.PaidSuggestedPostStars).Returns(paidSuggestedPostStars);
        mock.SetupGet(x => x.PaidSuggestedPostTon).Returns(paidSuggestedPostTon);
        mock.SetupGet(x => x.MessageType).Returns(MessageType.Text);
        return mock.Object;
    }

    private static IRequestInput CreateRequestInput(long userId)
    {
        var mock = new Mock<IRequestInput>(MockBehavior.Loose);
        mock.SetupGet(x => x.UserId).Returns(userId);
        mock.SetupGet(x => x.ConnectionId).Returns("test-conn");
        mock.SetupGet(x => x.RequestId).Returns(Guid.NewGuid());
        mock.SetupGet(x => x.ObjectId).Returns(0x8107455cu);
        mock.SetupGet(x => x.ReqMsgId).Returns(Random.Shared.NextInt64(1, long.MaxValue));
        mock.SetupGet(x => x.AuthKeyId).Returns(1001L);
        mock.SetupGet(x => x.PermAuthKeyId).Returns(1001L);
        mock.SetupGet(x => x.Layer).Returns(MyTelegramConsts.Layer);
        mock.SetupGet(x => x.Date).Returns(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        mock.SetupGet(x => x.DeviceType).Returns(DeviceType.Android);
        return mock.Object;
    }

    private sealed class ApprovalFixture
    {
        private readonly Dictionary<string, IMessageReadModel> _messages = new();
        private int _nextChannelMsgId = 1000;
        public List<SendMessageInput> SentInputs { get; } = [];
        public List<ICommand> PublishedCommands { get; } = [];
        private readonly ToggleSuggestedPostApprovalHandler _handler;

        public ApprovalFixture(IMongoDatabase database)
        {
            var peerHelper = new Mock<IPeerHelper>();
            peerHelper.Setup(x => x.GetPeer(It.IsAny<IInputPeer>(), It.IsAny<long>()))
                .Returns<IInputPeer, long>((p, _) => new Peer(PeerType.Channel, ((TInputPeerChannel)p).ChannelId));

            var queryProcessor = new Mock<IQueryProcessor>();
            queryProcessor.Setup(x => x.ProcessAsync(It.IsAny<GetMessageByIdQuery>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((GetMessageByIdQuery q, CancellationToken _) =>
                    _messages.TryGetValue(q.Id, out var m) ? m : null);
            var monoforum = CreateMonoforumChannel();
            var broadcast = CreateBroadcastChannel();
            queryProcessor.Setup(x => x.ProcessAsync(It.IsAny<GetChannelByIdQuery>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((GetChannelByIdQuery q, CancellationToken _) =>
                    q.ChannelId == MonoforumChannelId ? monoforum :
                    q.ChannelId == BroadcastChannelId ? broadcast : null);

            var messageAppService = new Mock<IMessageAppService>();
            messageAppService.Setup(x => x.SendMessageAsync(It.IsAny<List<SendMessageInput>>()))
                .Callback<List<SendMessageInput>>(inputs => SentInputs.AddRange(inputs))
                .Returns(Task.CompletedTask);

            var channelAppService = CreateChannelAppServiceMock();

            var commandBus = new Mock<ICommandBus>();
            commandBus.Setup(x => x.PublishAsync(It.IsAny<ICommand<MessageAggregate, MessageId, IExecutionResult>>(), It.IsAny<CancellationToken>()))
                .Callback<ICommand<MessageAggregate, MessageId, IExecutionResult>, CancellationToken>((cmd, _) => PublishedCommands.Add(cmd))
                .ReturnsAsync(ExecutionResult.Success());

            var idGenerator = new Mock<IIdGenerator>();
            idGenerator.Setup(x => x.NextIdAsync(It.IsAny<IdType>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => ++_nextChannelMsgId);

            _handler = new ToggleSuggestedPostApprovalHandler(
                peerHelper.Object,
                queryProcessor.Object,
                messageAppService.Object,
                channelAppService.Object,
                database,
                Mock.Of<IObjectMessageSender>(),
                commandBus.Object,
                idGenerator.Object,
                Mock.Of<IMessageEncryptionHelper>());
        }

        public IMessageReadModel AddSuggestion(int msgId, long senderUserId, bool sendAsChannel, ISuggestedPost suggestedPost)
        {
            var model = CreateMessageReadModel(msgId, MonoforumChannelId, senderUserId, sendAsChannel, suggestedPost);
            _messages[MessageId.Create(MonoforumChannelId, msgId).Value] = model;
            return model;
        }

        public void ResetCaptures()
        {
            SentInputs.Clear();
            PublishedCommands.Clear();
        }

        public Task InvokeAsync(long callerUserId, int msgId, bool reject, int? scheduleDate = null, string? rejectComment = null) =>
            _handler.HandleAsync(CreateRequestInput(callerUserId), new RequestToggleSuggestedPostApproval
            {
                Peer = new TInputPeerChannel { ChannelId = MonoforumChannelId },
                MsgId = msgId,
                Reject = reject,
                ScheduleDate = scheduleDate,
                RejectComment = rejectComment
            });
    }
}
