using System.Diagnostics.CodeAnalysis;
using EventFlow;
using EventFlow.Aggregates;
using EventFlow.Aggregates.ExecutionResults;
using EventFlow.Commands;
using EventFlow.Core;
using EventFlow.Queries;
using EventFlow.ReadStores;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Abstractions;
using MyTelegram.Converters.Requests.LayerN.Messages;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Channel;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Domain.Aggregates.Temp;
using MyTelegram.Domain.Sagas;
using MyTelegram.Domain.Shared;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Handlers.LatestLayer.Stories;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Business;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Entities;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.Scheduled;
using MyTelegram.Messenger.Services.Stats.Ingestion;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Messenger.Services.TopPeers;
using MyTelegram.Messenger.Services.VideoProcessing;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Impl;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Stories;
using MyTelegram.Services.Services;
using MyTelegram.TestBase;
using StackExchange.Redis;
using LayerNRequestToggleNoForwards = MyTelegram.Schema.Messages.LayerN.RequestToggleNoForwards;
using LayerNToggleNoForwardsHandler = MyTelegram.Messenger.Handlers.LatestLayer.LayerN.Messages.ToggleNoForwardsHandler;
using RequestToggleNoForwards = MyTelegram.Schema.Messages.RequestToggleNoForwards;

namespace MyTelegram.Messenger.Tests.ContentProtection;

public class ContentProtectionChallengerTests : MyTelegramTestBase
{
    private const long UserA = 2020001;
    private const long UserB = 2020002;
    private const long UserC = 2020003;
    private const long UserD = 2020004;
    private const long BotId = MyTelegramConsts.BotUserInitId + 77;
    private const long ChannelId = MyTelegramConsts.ChannelInitId + 88;

    [Fact]
    public void MessageAggregate_ExpireNoForwardsRequest_After_DeleteMessage_Emits_Nothing()
    {
        var id = MessageId.Create(UserA, 42);
        var requestInfo = CreateRequestInfo(UserA);
        var item = CreateRequestServiceMessageItem(UserA, UserB, 42, isOut: true);

        var outboxAgg = new MessageAggregate(id);
        outboxAgg.ApplyEvents([
            ToDomainEvent<MessageAggregate, MessageId, OutboxMessageCreatedEvent>(
                id,
                new OutboxMessageCreatedEvent(requestInfo, item, null, null, false, 1, null, null),
                1)
        ]);
        outboxAgg.DeleteMessage(requestInfo);
        var deletedEvent = outboxAgg.UncommittedEvents.Single().AggregateEvent.ShouldBeOfType<MessageDeleted4Event>();

        var reloadedOutbox = new MessageAggregate(id);
        reloadedOutbox.ApplyEvents([
            ToDomainEvent<MessageAggregate, MessageId, OutboxMessageCreatedEvent>(
                id,
                new OutboxMessageCreatedEvent(requestInfo, item, null, null, false, 1, null, null),
                1),
            ToDomainEvent<MessageAggregate, MessageId, MessageDeleted4Event>(id, deletedEvent, 2)
        ]);

        reloadedOutbox.ExpireNoForwardsRequest(requestInfo);
        reloadedOutbox.UncommittedEvents.ShouldBeEmpty();

        // Also cover inbox deletion (InboxMessageDeletedEvent and OtherPartyMessageDeletedEvent)
        var inboxId = MessageId.Create(UserB, 99);
        var inboxItem = CreateRequestServiceMessageItem(UserB, UserA, 99, isOut: false);
        var inboxAgg = new MessageAggregate(inboxId);
        inboxAgg.ApplyEvents([
            ToDomainEvent<MessageAggregate, MessageId, InboxMessageCreatedEvent>(
                inboxId,
                new InboxMessageCreatedEvent(requestInfo, inboxItem, 42),
                1),
            ToDomainEvent<MessageAggregate, MessageId, InboxMessageDeletedEvent>(
                inboxId,
                new InboxMessageDeletedEvent(requestInfo, UserB, 99, 42),
                2)
        ]);
        inboxAgg.ExpireNoForwardsRequest(requestInfo);
        inboxAgg.UncommittedEvents.ShouldBeEmpty();

        var otherDeletedAgg = new MessageAggregate(inboxId);
        otherDeletedAgg.ApplyEvents([
            ToDomainEvent<MessageAggregate, MessageId, InboxMessageCreatedEvent>(
                inboxId,
                new InboxMessageCreatedEvent(requestInfo, inboxItem, 42),
                1),
            ToDomainEvent<MessageAggregate, MessageId, OtherPartyMessageDeletedEvent>(
                inboxId,
                new OtherPartyMessageDeletedEvent(requestInfo, UserB, 99),
                2)
        ]);
        otherDeletedAgg.ExpireNoForwardsRequest(requestInfo);
        otherDeletedAgg.UncommittedEvents.ShouldBeEmpty();
    }

    [Fact]
    public async Task MessageReadModel_ApplyAsync_ExpiredEvent_On_Deleted_Blank_Model_Does_Not_Resurrect()
    {
        var id = MessageId.Create(UserA, 42);
        var item = CreateRequestServiceMessageItem(UserA, UserB, 42, isOut: true);
        var blankReadModel = new MessageReadModel();
        var context = new Mock<IReadModelContext>();

        await blankReadModel.ApplyAsync(
            context.Object,
            ADomainEvent<MessageAggregate, MessageId, MessageNoForwardsRequestExpiredEvent>(
                new MessageNoForwardsRequestExpiredEvent(CreateRequestInfo(UserA), item),
                id,
                2),
            CancellationToken.None);

        blankReadModel.Id.ShouldBeNull();
        blankReadModel.MessageAction.ShouldBeNull();
        blankReadModel.MessageActionData.ShouldBeNull();
        blankReadModel.EditDate.ShouldBeNull();
    }

    [RequiresMongoDbFact]
    public async Task PrivateChatNoForwardsService_Concurrent_TryClaimRequestAsync_Allows_Only_One_Winner()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var service = new PrivateChatNoForwardsService(mongo.Database);

        const int concurrency = 8;
        const int requestMsgId = 777;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, concurrency).Select(async idx =>
        {
            await gate.Task;
            return await service.TryClaimRequestAsync(UserA, requestMsgId, 1_700_000_000 + idx);
        }).ToArray();

        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        results.Count(x => x).ShouldBe(1);
        results.Count(x => !x).ShouldBe(concurrency - 1);

        var count = await mongo.Database.GetCollection<BsonDocument>("private_chat_noforwards_consumed_requests")
            .CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("_id", $"{UserA}_{requestMsgId}"));
        count.ShouldBe(1);

        // Subsequent sequential claim must also fail; different message id or owner still succeeds.
        (await service.TryClaimRequestAsync(UserA, requestMsgId, 1_700_000_100)).ShouldBeFalse();
        (await service.TryClaimRequestAsync(UserA, requestMsgId + 1, 1_700_000_100)).ShouldBeTrue();
        (await service.TryClaimRequestAsync(UserB, requestMsgId, 1_700_000_100)).ShouldBeTrue();
    }

    [RequiresMongoDbFact]
    public async Task PrivateChatNoForwardsService_Symmetry_StateTransitions_And_DualLegacyCleanup()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var service = new PrivateChatNoForwardsService(mongo.Database);
        var collection = mongo.Database.GetCollection<BsonDocument>("private_chat_noforwards");

        // Self/invalid ids are safe no-ops
        await service.SetEnabledAsync(UserA, UserA, enabled: true, now: 100);
        (await service.GetStateAsync(UserA, UserA)).ShouldBe(new PrivateChatNoForwardsState(false, 0));
        (await service.GetStateAsync(0, UserB)).ShouldBe(new PrivateChatNoForwardsState(false, 0));
        (await collection.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).ShouldBe(0);

        // Enable by UserA -> symmetric (A,B) and (B,A) map to identical canonical doc
        await service.SetEnabledAsync(UserA, UserB, enabled: true, now: 1000);
        var stateAB = await service.GetStateAsync(UserA, UserB);
        var stateBA = await service.GetStateAsync(UserB, UserA);
        stateAB.ShouldBe(new PrivateChatNoForwardsState(true, UserA));
        stateBA.ShouldBe(stateAB);
        (await service.IsProtectedAsync(UserA, UserB)).ShouldBeTrue();
        (await service.IsProtectedAsync(UserB, UserA)).ShouldBeTrue();

        var canonicalDocs = await collection.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
        canonicalDocs.Count.ShouldBe(1);
        canonicalDocs[0]["UserId1"].ToInt64().ShouldBe(Math.Min(UserA, UserB));
        canonicalDocs[0]["UserId2"].ToInt64().ShouldBe(Math.Max(UserA, UserB));

        // Disable by UserB clears EnabledByUserId to 0
        await service.SetEnabledAsync(UserB, UserA, enabled: false, now: 1005);
        (await service.GetStateAsync(UserA, UserB)).ShouldBe(new PrivateChatNoForwardsState(false, 0));
        (await service.GetStateAsync(UserB, UserA)).ShouldBe(new PrivateChatNoForwardsState(false, 0));
        (await service.IsProtectedAsync(UserA, UserB)).ShouldBeFalse();
        (await service.IsProtectedAsync(UserB, UserA)).ShouldBeFalse();

        // Legacy docs from both directions: earliest UpdatedAt wins, and SetEnabledAsync cleans up both
        const long legacyX = 2020100;
        const long legacyY = 2020200;
        await collection.InsertManyAsync(
        [
            new BsonDocument
            {
                ["OwnerUserId"] = legacyX,
                ["PeerUserId"] = legacyY,
                ["Enabled"] = true,
                ["UpdatedAt"] = 500
            },
            new BsonDocument
            {
                ["OwnerUserId"] = legacyY,
                ["PeerUserId"] = legacyX,
                ["Enabled"] = true,
                ["UpdatedAt"] = 400
            }
        ]);

        (await service.GetStateAsync(legacyX, legacyY)).ShouldBe(new PrivateChatNoForwardsState(true, legacyY));
        (await service.GetStateAsync(legacyY, legacyX)).ShouldBe(new PrivateChatNoForwardsState(true, legacyY));

        await service.SetEnabledAsync(legacyX, legacyY, enabled: true, now: 600);
        (await service.GetStateAsync(legacyX, legacyY)).ShouldBe(new PrivateChatNoForwardsState(true, legacyX));
        (await service.GetStateAsync(legacyY, legacyX)).ShouldBe(new PrivateChatNoForwardsState(true, legacyX));

        var remainingLegacy = await collection.CountDocumentsAsync(Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Or(
                Builders<BsonDocument>.Filter.Eq("OwnerUserId", legacyX),
                Builders<BsonDocument>.Filter.Eq("OwnerUserId", legacyY)),
            Builders<BsonDocument>.Filter.Exists("UserId1", false)));
        remainingLegacy.ShouldBe(0);
    }

    [Fact]
    public async Task MessageAppService_NewNoncontactPeersRequirePremium_Allows_NoForwards_Service_Messages_Only()
    {
        var privacyAppService = new Mock<IPrivacyAppService>();
        privacyAppService
            .Setup(x => x.GetGlobalPrivacySettingsAsync(UserB))
            .ReturnsAsync(new GlobalPrivacySettingsCacheItem(
                ArchiveAndMuteNewNoncontactPeers: false,
                KeepArchivedUnmuted: false,
                KeepArchivedFolders: false,
                HideReadMarks: false,
                NewNoncontactPeersRequirePremium: true,
                NoncontactPeersPaidStars: null));

        var userAppService = new Mock<IUserAppService>();
        var nonPremiumCaller = new Mock<IUserReadModel>();
        nonPremiumCaller.SetupGet(x => x.UserId).Returns(UserA);
        nonPremiumCaller.SetupGet(x => x.Premium).Returns(false);
        nonPremiumCaller.SetupGet(x => x.IsDeleted).Returns(false);

        var targetUser = new Mock<IUserReadModel>();
        targetUser.SetupGet(x => x.UserId).Returns(UserB);
        targetUser.SetupGet(x => x.IsDeleted).Returns(false);

        userAppService
            .Setup(x => x.GetAsync(It.IsAny<long>()))
            .Returns((long id) => Task.FromResult(id == UserA ? nonPremiumCaller.Object : targetUser.Object));
        userAppService
            .Setup(x => x.GetAsync(It.IsAny<long?>()))
            .Returns((long? id) => Task.FromResult<IUserReadModel?>(id == UserA ? nonPremiumCaller.Object : targetUser.Object));

        var contactAppService = new Mock<IContactAppService>();
        contactAppService.Setup(x => x.GetContactTypeAsync(UserA, UserB)).ReturnsAsync(ContactType.None);

        var nextMsgId = 10;
        var idGenerator = new Mock<IIdGenerator>();
        idGenerator.Setup(x => x.NextIdAsync(IdType.MessageId, UserA, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Interlocked.Increment(ref nextMsgId));

        var publishedCommands = new List<StartSendMessageCommand>();
        var commandBus = new Mock<ICommandBus>();
        commandBus
            .Setup(x => x.PublishAsync(It.IsAny<StartSendMessageCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<TempAggregate, TempId, IExecutionResult>, CancellationToken>((cmd, _) =>
                publishedCommands.Add((StartSendMessageCommand)cmd))
            .ReturnsAsync(ExecutionResult.Success());

        var messageEntityService = new Mock<IMessageEntityService>();
        messageEntityService
            .Setup(x => x.ProcessAsync(It.IsAny<string?>(), It.IsAny<IEnumerable<IMessageEntity>?>(), It.IsAny<Peer>(), It.IsAny<MessageEntityProcessingOptions?>()))
            .ReturnsAsync(new MessageEntityProcessingResult(null, null));

        var sut = CreateMessageAppService(
            commandBus: commandBus.Object,
            userAppService: userAppService.Object,
            privacyAppService: privacyAppService.Object,
            contactAppService: contactAppService.Object,
            idGenerator: idGenerator.Object,
            messageEntityService: messageEntityService.Object);

        var reqInfo = CreateRequestInfo(UserA);
        var toPeer = new Peer(PeerType.User, UserB);

        // 1. Plain text message is blocked by NewNoncontactPeersRequirePremium
        var textEx = await Should.ThrowAsync<RpcException>(() => sut.SendMessageAsync([
            new SendMessageInput(reqInfo, UserA, toPeer, "hi", 1L)
        ]));
        textEx.RpcError.ShouldBe(RpcErrors.RpcErrors406.PrivacyPremiumRequired);

        // 2. Unrelated MessageService (e.g. phone call) is STILL blocked
        var otherServiceEx = await Should.ThrowAsync<RpcException>(() => sut.SendMessageAsync([
            new SendMessageInput(
                reqInfo,
                UserA,
                toPeer,
                string.Empty,
                2L,
                sendMessageType: SendMessageType.MessageService,
                messageAction: new TMessageActionPhoneCall { CallId = 123 })
        ]));
        otherServiceEx.RpcError.ShouldBe(RpcErrors.RpcErrors406.PrivacyPremiumRequired);

        // 3. TMessageActionNoForwardsToggle bypasses NewNoncontactPeersRequirePremium
        await sut.SendMessageAsync([
            new SendMessageInput(
                reqInfo,
                UserA,
                toPeer,
                string.Empty,
                3L,
                sendMessageType: SendMessageType.MessageService,
                messageAction: new TMessageActionNoForwardsToggle { PrevValue = false, NewValue = true })
        ]);

        // 4. TMessageActionNoForwardsRequest bypasses NewNoncontactPeersRequirePremium
        await sut.SendMessageAsync([
            new SendMessageInput(
                reqInfo,
                UserA,
                toPeer,
                string.Empty,
                4L,
                sendMessageType: SendMessageType.MessageService,
                messageAction: new TMessageActionNoForwardsRequest { Expired = false, PrevValue = true, NewValue = false })
        ]);

        publishedCommands.Count.ShouldBe(2);
        publishedCommands[0].SendMessageItems.Single().MessageItem.MessageActionType.ShouldBe(MessageActionType.NoForwardsToggle);
        publishedCommands[1].SendMessageItems.Single().MessageItem.MessageActionType.ShouldBe(MessageActionType.NoForwardsRequest);
    }

    [Fact]
    public void ChannelAggregate_Admin_With_All_AdminFlags_Still_Throws_ChatAdminRequired_On_ToggleNoForwards()
    {
        var creatorId = UserA;
        var adminId = UserB;
        var channelId = ChannelId;
        var aggregateId = MyTelegram.Domain.Aggregates.Channel.ChannelId.Create(channelId);

        var createdEvent = new ChannelCreatedEvent(
            CreateRequestInfo(creatorId),
            channelId,
            creatorId,
            broadcast: true,
            megaGroup: false,
            title: "Protected Channel",
            about: null,
            geoPoint: null,
            address: null,
            accessHash: 12345L,
            date: 1_700_000_000,
            randomId: 1L,
            messageAction: new TMessageActionChannelCreate { Title = "Protected Channel" },
            ttlPeriod: null,
            migratedFromChat: false,
            migratedFromChatId: null,
            migratedMaxId: null,
            photoId: null,
            autoCreateFromChat: false,
            ttlFromDefaultSetting: false,
            memberUserIds: [],
            botUserIds: [],
            forum: false,
            forumTabs: false,
            missingInviteeUserIds: []);
        var allAdminRights = new ChatAdminRights(
            changeInfo: true,
            postMessages: true,
            editMessages: true,
            deleteMessages: true,
            banUsers: true,
            inviteUsers: true,
            pinMessages: true,
            addAdmins: true,
            anonymous: true,
            manageCall: true,
            other: true,
            manageTopics: true,
            postStories: true,
            editStories: true,
            deleteStories: true,
            manageDirectMessages: true,
            manageRanks: true);

        var promotedEvent = new ChannelAdminRightsEditedEvent(
            CreateRequestInfo(creatorId),
            channelId,
            creatorId,
            true,
            adminId,
            false,
            true,
            true,
            allAdminRights,
            "Owner-equivalent admin",
            false,
            100,
            createdEvent.Broadcast,
            false);

        var aggregate = new ChannelAggregate(aggregateId);
        aggregate.ApplyEvents([
            ToDomainEvent<ChannelAggregate, ChannelId, ChannelCreatedEvent>(aggregateId, createdEvent, 1),
            ToDomainEvent<ChannelAggregate, ChannelId, ChannelAdminRightsEditedEvent>(aggregateId, promotedEvent, 2)
        ]);

        var ex = Should.Throw<RpcException>(() =>
            aggregate.ToggleChannelNoForwards(CreateRequestInfo(adminId), true));

        ex.RpcError.ShouldBe(RpcErrors.RpcErrors400.ChatAdminRequired);
        aggregate.UncommittedEvents.ShouldBeEmpty();
    }

    [RequiresMongoDbFact]
    public async Task LayerN_ToggleNoForwardsHandler_Enforces_CreatorOnly_Bot_And_MissingChannel()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var creatorId = UserA;
        var fullAdminId = UserB;

        var channelReadModel = new Mock<IChannelReadModel>();
        channelReadModel.SetupGet(x => x.ChannelId).Returns(ChannelId);
        channelReadModel.SetupGet(x => x.CreatorId).Returns(creatorId);

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor
            .Setup(x => x.ProcessAsync(It.Is<GetChannelByIdQuery>(q => q.ChannelId == ChannelId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channelReadModel.Object);
        queryProcessor
            .Setup(x => x.ProcessAsync(It.Is<GetChannelByIdQuery>(q => q.ChannelId == ChannelId + 999), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IChannelReadModel?)null);

        var aggregateId = MyTelegram.Domain.Aggregates.Channel.ChannelId.Create(ChannelId);
        var createdEvent = new ChannelCreatedEvent(
            CreateRequestInfo(creatorId),
            ChannelId,
            creatorId,
            broadcast: true,
            megaGroup: false,
            title: "LayerN Channel",
            about: null,
            geoPoint: null,
            address: null,
            accessHash: 12345L,
            date: 1_700_000_000,
            randomId: 1L,
            messageAction: new TMessageActionChannelCreate { Title = "LayerN Channel" },
            ttlPeriod: null,
            migratedFromChat: false,
            migratedFromChatId: null,
            migratedMaxId: null,
            photoId: null,
            autoCreateFromChat: false,
            ttlFromDefaultSetting: false,
            memberUserIds: [],
            botUserIds: [],
            forum: false,
            forumTabs: false,
            missingInviteeUserIds: []);
        var allRights = new ChatAdminRights(true, true, true, true, true, true, true, true, true, true, true, true, true, true, true, true, true);
        var promotedEvent = new ChannelAdminRightsEditedEvent(
            CreateRequestInfo(creatorId), ChannelId, creatorId, true, fullAdminId, false, true, true, allRights, "FullAdmin", false, 100, createdEvent.Broadcast, false);

        var publishedToggleCommands = new List<ToggleChannelNoForwardsCommand>();
        var commandBus = new Mock<ICommandBus>();
        commandBus
            .Setup(x => x.PublishAsync(It.IsAny<ToggleChannelNoForwardsCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<ChannelAggregate, ChannelId, IExecutionResult>, CancellationToken>((cmd, _) =>
            {
                var toggleCmd = (ToggleChannelNoForwardsCommand)cmd;
                var agg = new ChannelAggregate(aggregateId);
                agg.ApplyEvents([
                    ToDomainEvent<ChannelAggregate, ChannelId, ChannelCreatedEvent>(aggregateId, createdEvent, 1),
                    ToDomainEvent<ChannelAggregate, ChannelId, ChannelAdminRightsEditedEvent>(aggregateId, promotedEvent, 2)
                ]);
                agg.ToggleChannelNoForwards(toggleCmd.RequestInfo, toggleCmd.Enabled);
                publishedToggleCommands.Add(toggleCmd);
            })
            .ReturnsAsync(ExecutionResult.Success());

        var channelAppService = new Mock<IChannelAppService>();
        var latestHandler = new ToggleNoForwardsHandler(
            commandBus.Object,
            new PeerHelper(),
            Moq.Mock.Of<IMessageAppService>(),
            mongo.Database,
            new PrivateChatNoForwardsService(mongo.Database),
            Moq.Mock.Of<IAccessHashHelper2>(),
            channelAppService.Object,
            Moq.Mock.Of<IUserAppService>(),
            queryProcessor.Object,
            Moq.Mock.Of<IRandomHelper>());

        var layerNHandler = new LayerNToggleNoForwardsHandler(
            new SingleHandlerHelper(0xb2081a35, latestHandler),
            new ToggleNoForwardsConverter());

        // 1. Admin with ALL rights calling legacy #b11eafa2 gets 400 CHAT_ADMIN_REQUIRED
        var adminEx = await Should.ThrowAsync<RpcException>(() => layerNHandler.HandleAsync(
            CreateRequestInput(fullAdminId),
            new LayerNRequestToggleNoForwards
            {
                Peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 1 },
                Enabled = true
            }));
        adminEx.RpcError.ShouldBe(RpcErrors.RpcErrors400.ChatAdminRequired);

        // 2. Bot calling legacy #b11eafa2 gets 400 BOT_METHOD_INVALID
        var botEx = await Should.ThrowAsync<RpcException>(() => layerNHandler.HandleAsync(
            CreateRequestInput(BotId),
            new LayerNRequestToggleNoForwards
            {
                Peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 1 },
                Enabled = true
            }));
        botEx.RpcError.ShouldBe(RpcErrors.RpcErrors400.BotMethodInvalid);

        // 3. Non-existent channel gets 400 PEER_ID_INVALID
        var missingEx = await Should.ThrowAsync<RpcException>(() => layerNHandler.HandleAsync(
            CreateRequestInput(creatorId),
            new LayerNRequestToggleNoForwards
            {
                Peer = new TInputPeerChannel { ChannelId = ChannelId + 999, AccessHash = 1 },
                Enabled = true
            }));
        missingEx.RpcError.ShouldBe(RpcErrors.RpcErrors400.PeerIdInvalid);

        // 4. Creator succeeds and invalidates cache
        var result = await layerNHandler.HandleAsync(
            CreateRequestInput(creatorId),
            new LayerNRequestToggleNoForwards
            {
                Peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 1 },
                Enabled = true
            });
        result.ShouldBeNull();
        publishedToggleCommands.ShouldHaveSingleItem().Enabled.ShouldBeTrue();
        channelAppService.Verify(x => x.InvalidateCache(ChannelId), Times.Once);
    }

    [RequiresMongoDbFact]
    public async Task SendStoryHandler_Rejects_IsLive_Hidden_And_NoForwards_Before_Allocating_StoryId_Or_Media()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var stories = mongo.Database.GetCollection<StoryDocument>("stories");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await stories.InsertManyAsync(
        [
            new StoryDocument
            {
                OwnerPeerId = UserB,
                OwnerPeerType = StoryHelper.PeerTypeUser,
                StoryId = 10,
                Date = now - 60,
                ExpireDate = now + 86400,
                MediaType = StoryHelper.MediaTypePhoto,
                MediaFileId = 9100,
                IsLive = true,
                NoForwards = false
            },
            new StoryDocument
            {
                OwnerPeerId = UserB,
                OwnerPeerType = StoryHelper.PeerTypeUser,
                StoryId = 11,
                Date = now - 60,
                ExpireDate = now + 86400,
                MediaType = StoryHelper.MediaTypePhoto,
                MediaFileId = 9101,
                IsLive = false,
                NoForwards = false,
                PrivacyRules = [new StoryPrivacyRule { Type = StoryPrivacyRuleType.DisallowAll }]
            },
            new StoryDocument
            {
                OwnerPeerId = UserB,
                OwnerPeerType = StoryHelper.PeerTypeUser,
                StoryId = 12,
                Date = now - 60,
                ExpireDate = now + 86400,
                MediaType = StoryHelper.MediaTypePhoto,
                MediaFileId = 9102,
                IsLive = false,
                NoForwards = true,
                PrivacyRules = [new StoryPrivacyRule { Type = StoryPrivacyRuleType.DisallowAll }]
            },
            new StoryDocument
            {
                OwnerPeerId = UserB,
                OwnerPeerType = StoryHelper.PeerTypeUser,
                StoryId = 13,
                Date = now - 60,
                ExpireDate = now + 86400,
                MediaType = StoryHelper.MediaTypePhoto,
                MediaFileId = 9103,
                IsLive = false,
                NoForwards = true
            }
        ]);

        var idGenerator = new Mock<IIdGenerator>(MockBehavior.Strict);
        var storyMediaService = new Mock<IStoryMediaService>(MockBehavior.Strict);
        var userAppService = new Mock<IUserAppService>();
        var caller = new Mock<IUserReadModel>();
        caller.SetupGet(x => x.UserId).Returns(UserA);
        caller.SetupGet(x => x.Premium).Returns(true);
        userAppService.Setup(x => x.GetAsync((long?)UserA)).ReturnsAsync(caller.Object);

        var storyAccessService = new Mock<IStoryAccessService>();
        storyAccessService
            .Setup(x => x.ResolveOwnedPeerAsync(It.IsAny<IInputPeer?>(), UserA, StoryRight.Post))
            .ReturnsAsync((UserA, StoryHelper.PeerTypeUser));
        storyAccessService
            .Setup(x => x.ResolveReadablePeerAsync(It.IsAny<IInputPeer?>(), UserA))
            .ReturnsAsync((UserB, StoryHelper.PeerTypeUser));
        storyAccessService
            .Setup(x => x.GetViewerContextAsync(UserA, It.IsAny<IEnumerable<long>?>()))
            .ReturnsAsync(StoryViewerContext.Empty(UserA));

        var handler = new SendStoryHandler(
            idGenerator.Object,
            mongo.Database,
            Moq.Mock.Of<IMetricsStore>(),
            userAppService.Object,
            Moq.Mock.Of<ITokenizer>(),
            storyAccessService.Object,
            Moq.Mock.Of<IStoryAlbumService>(),
            new StoryConfigProvider(new AppConfigHelper()),
            storyMediaService.Object,
            Moq.Mock.Of<IStoryUpdatesSender>(),
            Moq.Mock.Of<IMessageEntityService>(),
            Moq.Mock.Of<IFileReferenceHelper>(),
            Moq.Mock.Of<IBoostLevelCalculator>());

        RequestSendStory BuildRepostRequest(int sourceStoryId, long randomId) => new()
        {
            Peer = new TInputPeerSelf(),
            Media = new TInputMediaEmpty(),
            PrivacyRules = [new TInputPrivacyValueAllowAll()],
            RandomId = randomId,
            FwdFromId = new TInputPeerUser { UserId = UserB },
            FwdFromStory = sourceStoryId
        };

        var liveEx = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(CreateRequestInput(UserA), BuildRepostRequest(10, 1001)));
        liveEx.RpcError.ShouldBe(RpcErrors.RpcErrors400.StoryIdInvalid);

        var hiddenEx = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(CreateRequestInput(UserA), BuildRepostRequest(11, 1002)));
        hiddenEx.RpcError.ShouldBe(RpcErrors.RpcErrors400.StoryIdInvalid);

        // Hidden + NoForwards must still report STORY_ID_INVALID rather than leaking CHAT_FORWARDS_RESTRICTED
        var hiddenProtectedEx = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(CreateRequestInput(UserA), BuildRepostRequest(12, 1003)));
        hiddenProtectedEx.RpcError.ShouldBe(RpcErrors.RpcErrors400.StoryIdInvalid);

        var noForwardsEx = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(CreateRequestInput(UserA), BuildRepostRequest(13, 1004)));
        noForwardsEx.RpcError.ShouldBe(RpcErrors.RpcErrors400.ChatForwardsRestricted);

        idGenerator.Verify(x => x.NextIdAsync(It.IsAny<IdType>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        storyMediaService.Verify(x => x.SaveStoryMediaAsync(It.IsAny<IInputMedia>(), It.IsAny<long>()), Times.Never);
        storyMediaService.Verify(x => x.SaveStoryMediaAsync(It.IsAny<IInputMedia>()), Times.Never);
    }

    [RequiresMongoDbFact]
    public async Task MediaHelper_CreateMediaStory_Resolves_InputPeerSelf_And_Checks_ChannelReadAccess()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var stories = mongo.Database.GetCollection<StoryDocument>("stories");
        await stories.InsertManyAsync(
        [
            new StoryDocument
            {
                OwnerPeerId = UserA,
                OwnerPeerType = StoryHelper.PeerTypeUser,
                StoryId = 1,
                Date = 1_700_000_000,
                ExpireDate = 1_700_086_400,
                MediaType = StoryHelper.MediaTypePhoto,
                MediaFileId = 9001,
                NoForwards = true
            },
            new StoryDocument
            {
                OwnerPeerId = ChannelId,
                OwnerPeerType = StoryHelper.PeerTypeChannel,
                StoryId = 2,
                Date = 1_700_000_000,
                ExpireDate = 1_700_086_400,
                MediaType = StoryHelper.MediaTypePhoto,
                MediaFileId = 9002,
                NoForwards = false
            }
        ]);

        var fileRefHelper = new Mock<IFileReferenceHelper>();
        fileRefHelper.Setup(x => x.Create(It.IsAny<AccessHashType>(), It.IsAny<long>())).Returns([]);

        var storyAccessService = new Mock<IStoryAccessService>();
        storyAccessService
            .Setup(x => x.GetViewerContextAsync(UserA, It.IsAny<IEnumerable<long>?>()))
            .ReturnsAsync(StoryViewerContext.Empty(UserA));
        storyAccessService
            .Setup(x => x.ResolveReadablePeerAsync(It.Is<IInputPeer>(p => p is TInputPeerChannel), UserA))
            .ThrowsAsync(new RpcException(RpcErrors.RpcErrors406.ChannelPrivate));

        var options = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        options.Setup(x => x.CurrentValue).Returns(new MyTelegramMessengerServerOptions());

        var mediaHelper = new MediaHelper(
            options.Object,
            Moq.Mock.Of<ICacheManager<UserCacheItem>>(),
            Moq.Mock.Of<IQueryProcessor>(),
            new PeerHelper(),
            Moq.Mock.Of<IObjectMapper>(),
            Moq.Mock.Of<ICommandBus>(),
            NullLogger<MediaHelper>.Instance,
            fileRefHelper.Object,
            mongo.Database,
            storyAccessService.Object);

        // InputPeerSelf resolves to UserA and enforces UserA's own NoForwards flag
        var selfRestrictedEx = await Should.ThrowAsync<RpcException>(() =>
            mediaHelper.SaveMediaAsync(new TInputMediaStory { Peer = new TInputPeerSelf(), Id = 1 }, UserA));
        selfRestrictedEx.RpcError.ShouldBe(RpcErrors.RpcErrors400.ChatForwardsRestricted);

        // Channel story invokes ResolveReadablePeerAsync and rejects unreadable channel
        var channelEx = await Should.ThrowAsync<RpcException>(() =>
            mediaHelper.SaveMediaAsync(
                new TInputMediaStory { Peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 1 }, Id = 2 },
                UserA));
        channelEx.RpcError.ShouldBe(RpcErrors.RpcErrors406.ChannelPrivate);
    }

    [RequiresMongoDbFact]
    public async Task ForwardMessagesHandler_MixedPeerMessages_And_ProtectedPrivateChat_Fail_Before_Stars_Deduction()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, UserA, 100);

        var msgInPeerB = new Mock<IMessageReadModel>();
        msgInPeerB.SetupGet(x => x.Id).Returns(MessageId.Create(UserA, 10).Value);
        msgInPeerB.SetupGet(x => x.MessageId).Returns(10);
        msgInPeerB.SetupGet(x => x.OwnerPeerId).Returns(UserA);
        msgInPeerB.SetupGet(x => x.ToPeerType).Returns(PeerType.User);
        msgInPeerB.SetupGet(x => x.ToPeerId).Returns(UserB);
        msgInPeerB.SetupGet(x => x.SenderPeerId).Returns(UserB);
        msgInPeerB.SetupGet(x => x.SendMessageType).Returns(SendMessageType.Text);
        msgInPeerB.SetupGet(x => x.Message).Returns("hello");
        msgInPeerB.SetupGet(x => x.NoForwards).Returns(false);

        var msgInPeerC = new Mock<IMessageReadModel>();
        msgInPeerC.SetupGet(x => x.Id).Returns(MessageId.Create(UserA, 11).Value);
        msgInPeerC.SetupGet(x => x.MessageId).Returns(11);
        msgInPeerC.SetupGet(x => x.OwnerPeerId).Returns(UserA);
        msgInPeerC.SetupGet(x => x.ToPeerType).Returns(PeerType.User);
        msgInPeerC.SetupGet(x => x.ToPeerId).Returns(UserC);
        msgInPeerC.SetupGet(x => x.SenderPeerId).Returns(UserC);
        msgInPeerC.SetupGet(x => x.SendMessageType).Returns(SendMessageType.Text);
        msgInPeerC.SetupGet(x => x.Message).Returns("world");
        msgInPeerC.SetupGet(x => x.NoForwards).Returns(false);

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor
            .Setup(x => x.ProcessAsync(It.IsAny<GetMessagesQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GetMessagesQuery q, CancellationToken _) =>
                q.MessageIdList!.Contains(11)
                    ? [msgInPeerB.Object, msgInPeerC.Object]
                    : [msgInPeerB.Object]);

        queryProcessor
            .Setup(x => x.ProcessAsync(It.Is<GetGlobalPrivacySettingsQuery>(q => q.UserId == UserD), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GlobalPrivacySettings(false, false, false, false, false, NoncontactPeersPaidStars: 50));

        var userAppService = new Mock<IUserAppService>();
        var targetUserD = new Mock<IUserReadModel>();
        targetUserD.SetupGet(x => x.UserId).Returns(UserD);
        targetUserD.SetupGet(x => x.IsDeleted).Returns(false);
        userAppService.Setup(x => x.GetAsync(UserD)).ReturnsAsync(targetUserD.Object);

        var privateNoForwards = new PrivateChatNoForwardsService(mongo.Database);
        var commandBus = new Mock<ICommandBus>(MockBehavior.Strict);

        var handler = new ForwardMessagesHandler(
            commandBus.Object,
            new PeerHelper(),
            Moq.Mock.Of<IChannelAppService>(),
            Moq.Mock.Of<IMessageAppService>(),
            queryProcessor.Object,
            mongo.Database,
            Moq.Mock.Of<IObjectMessageSender>(),
            Moq.Mock.Of<IMessageEncryptionHelper>(),
            Moq.Mock.Of<IBlockCacheAppService>(),
            Moq.Mock.Of<IPrivacyAppService>(),
            userAppService.Object,
            Moq.Mock.Of<IMessageEffectAppService>(),
            Moq.Mock.Of<ITopPeerUsageRecorder>(),
            Moq.Mock.Of<IBotBroadcastLimiter>(),
            privateNoForwards,
            Moq.Mock.Of<IBoostService>());

        // 1. Mixed [msg from UserB, msg from UserC] while claiming FromPeer = UserB throws 400 MESSAGE_ID_INVALID before Stars deduction
        var mixedEx = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateRequestInput(UserA),
            new MyTelegram.Schema.Messages.RequestForwardMessages
            {
                FromPeer = new TInputPeerUser { UserId = UserB },
                ToPeer = new TInputPeerUser { UserId = UserD },
                Id = [10, 11],
                RandomId = [1001L, 1002L],
                AllowPaidStars = 50
            }));
        mixedEx.RpcError.ShouldBe(RpcErrors.RpcErrors400.MessageIdInvalid);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserA)).ShouldBe(100);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserD)).ShouldBe(0);

        // 2. Forwarding from protected private chat (UserA, UserB) throws 406 CHAT_FORWARDS_RESTRICTED before Stars deduction
        await privateNoForwards.SetEnabledAsync(UserB, UserA, enabled: true, now: 1_700_000_000);
        var protectedEx = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateRequestInput(UserA),
            new MyTelegram.Schema.Messages.RequestForwardMessages
            {
                FromPeer = new TInputPeerUser { UserId = UserB },
                ToPeer = new TInputPeerUser { UserId = UserD },
                Id = [10],
                RandomId = [1003L],
                AllowPaidStars = 50
            }));
        protectedEx.RpcError.ShouldBe(RpcErrors.RpcErrors406.ChatForwardsRestricted);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserA)).ShouldBe(100);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserD)).ShouldBe(0);

        var txCount = await mongo.Database.GetCollection<BsonDocument>("star-transactions")
            .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty);
        txCount.ShouldBe(0);

        // 3. FromPeer = TInputPeerSelf with mixed [selfMsg, peerMsg] also throws 400 MESSAGE_ID_INVALID before Stars deduction
        var selfMsg = new Mock<IMessageReadModel>();
        selfMsg.SetupGet(x => x.Id).Returns(MessageId.Create(UserA, 20).Value);
        selfMsg.SetupGet(x => x.MessageId).Returns(20);
        selfMsg.SetupGet(x => x.OwnerPeerId).Returns(UserA);
        selfMsg.SetupGet(x => x.ToPeerType).Returns(PeerType.User);
        selfMsg.SetupGet(x => x.ToPeerId).Returns(UserA);
        selfMsg.SetupGet(x => x.SenderPeerId).Returns(UserA);
        selfMsg.SetupGet(x => x.SendMessageType).Returns(SendMessageType.Text);
        selfMsg.SetupGet(x => x.Message).Returns("saved");
        selfMsg.SetupGet(x => x.NoForwards).Returns(false);

        queryProcessor
            .Setup(x => x.ProcessAsync(It.Is<GetMessagesQuery>(q => q.MessageIdList!.Contains(20)), It.IsAny<CancellationToken>()))
            .ReturnsAsync([selfMsg.Object, msgInPeerC.Object]);

        var selfMixedEx = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateRequestInput(UserA),
            new MyTelegram.Schema.Messages.RequestForwardMessages
            {
                FromPeer = new TInputPeerSelf(),
                ToPeer = new TInputPeerUser { UserId = UserD },
                Id = [20, 11],
                RandomId = [1004L, 1005L],
                AllowPaidStars = 50
            }));
        selfMixedEx.RpcError.ShouldBe(RpcErrors.RpcErrors400.MessageIdInvalid);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserA)).ShouldBe(100);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserD)).ShouldBe(0);
    }

    [RequiresMongoDbFact]
    public async Task SendMediaHandler_ProtectedStory_With_PaidRecipient_Throws_Before_Stars_Deduction()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, UserA, 100);
        await mongo.Database.GetCollection<StoryDocument>("stories").InsertOneAsync(new StoryDocument
        {
            OwnerPeerId = UserB,
            OwnerPeerType = StoryHelper.PeerTypeUser,
            StoryId = 55,
            Date = 1_700_000_000,
            ExpireDate = 1_700_086_400,
            MediaType = StoryHelper.MediaTypePhoto,
            MediaFileId = 9555,
            NoForwards = true
        });

        var fileRefHelper = new Mock<IFileReferenceHelper>();
        fileRefHelper.Setup(x => x.Create(It.IsAny<AccessHashType>(), It.IsAny<long>())).Returns([]);

        var storyAccessService = new Mock<IStoryAccessService>();
        storyAccessService
            .Setup(x => x.GetViewerContextAsync(UserA, It.IsAny<IEnumerable<long>?>()))
            .ReturnsAsync(StoryViewerContext.Empty(UserA));

        var options = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        options.Setup(x => x.CurrentValue).Returns(new MyTelegramMessengerServerOptions());

        var mediaHelper = new MediaHelper(
            options.Object,
            Moq.Mock.Of<ICacheManager<UserCacheItem>>(),
            Moq.Mock.Of<IQueryProcessor>(),
            new PeerHelper(),
            Moq.Mock.Of<IObjectMapper>(),
            Moq.Mock.Of<ICommandBus>(),
            NullLogger<MediaHelper>.Instance,
            fileRefHelper.Object,
            mongo.Database,
            storyAccessService.Object);

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor
            .Setup(x => x.ProcessAsync(It.Is<GetGlobalPrivacySettingsQuery>(q => q.UserId == UserD), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GlobalPrivacySettings(false, false, false, false, false, NoncontactPeersPaidStars: 50));

        var userAppService = new Mock<IUserAppService>();
        var targetUserD = new Mock<IUserReadModel>();
        targetUserD.SetupGet(x => x.UserId).Returns(UserD);
        targetUserD.SetupGet(x => x.IsDeleted).Returns(false);
        userAppService.Setup(x => x.GetAsync(UserD)).ReturnsAsync(targetUserD.Object);

        var handler = new SendMediaHandler(
            mediaHelper,
            CreateMessageAppService(userAppService: userAppService.Object),
            new PeerHelper(),
            Moq.Mock.Of<IRandomHelper>(),
            Moq.Mock.Of<ICommandBus>(),
            Moq.Mock.Of<IPrivacyAppService>(),
            queryProcessor.Object,
            mongo.Database,
            Moq.Mock.Of<IObjectMessageSender>(),
            Moq.Mock.Of<IIdGenerator>(),
            userAppService.Object,
            Moq.Mock.Of<IMessageEffectAppService>(),
            Moq.Mock.Of<IBotFatherBotService>(),
            Moq.Mock.Of<IMessageEntityService>(),
            Moq.Mock.Of<MyTelegram.Messenger.Services.Gifs.ISentGifProcessor>(),
            Moq.Mock.Of<MyTelegram.Messenger.Services.Stickers.ISentStickerProcessor>(),
            Moq.Mock.Of<MyTelegram.Messenger.Services.Stickers.IAttachedStickerRecorder>(),
            fileRefHelper.Object,
            Moq.Mock.Of<IPremiumLimitGuard>(),
            Moq.Mock.Of<IPremiumBotService>(),
            Moq.Mock.Of<IBotBroadcastLimiter>(),
            Moq.Mock.Of<MyTelegram.Messenger.Services.PaidMedia.IPaidMediaService>(),
            Moq.Mock.Of<IAccessHashHelper2>());

        var ex = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateRequestInput(UserA),
            new MyTelegram.Schema.Messages.RequestSendMedia
            {
                Peer = new TInputPeerUser { UserId = UserD },
                Media = new TInputMediaStory { Peer = new TInputPeerUser { UserId = UserB }, Id = 55 },
                Message = string.Empty,
                RandomId = 888888L,
                AllowPaidStars = 50
            }));

        ex.RpcError.ShouldBe(RpcErrors.RpcErrors400.ChatForwardsRestricted);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserA)).ShouldBe(100);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserD)).ShouldBe(0);
    }

    [RequiresMongoDbFact]
    public async Task SendMessageHandler_CrossChatReply_To_ProtectedChannel_With_PaidRecipient_Throws_Before_Stars_Deduction()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, UserA, 100);

        var protectedChannel = new Mock<IChannelReadModel>();
        protectedChannel.SetupGet(x => x.ChannelId).Returns(ChannelId);
        protectedChannel.SetupGet(x => x.NoForwards).Returns(true);

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor
            .Setup(x => x.ProcessAsync(It.Is<GetChannelByIdQuery>(q => q.ChannelId == ChannelId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(protectedChannel.Object);

        var privacyAppService = new Mock<IPrivacyAppService>();
        privacyAppService
            .Setup(x => x.GetGlobalPrivacySettingsAsync(UserD))
            .ReturnsAsync(new GlobalPrivacySettingsCacheItem(false, false, false, false, false, NoncontactPeersPaidStars: 50));

        var userAppService = new Mock<IUserAppService>();
        var targetUserD = new Mock<IUserReadModel>();
        targetUserD.SetupGet(x => x.UserId).Returns(UserD);
        targetUserD.SetupGet(x => x.IsDeleted).Returns(false);
        userAppService.Setup(x => x.GetAsync(UserD)).ReturnsAsync(targetUserD.Object);

        var messageAppService = CreateMessageAppService(
            queryProcessor: queryProcessor.Object,
            userAppService: userAppService.Object,
            privacyAppService: privacyAppService.Object);

        var redisDb = RedisStringSetTrueProxy.Create();
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(x => x.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(redisDb);

        var options = Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions());
        var handler = new SendMessageHandler(
            messageAppService,
            new PeerHelper(),
            Moq.Mock.Of<IChannelAppService>(),
            options,
            queryProcessor.Object,
            redis.Object,
            mongo.Database,
            Moq.Mock.Of<IBotFatherBotService>(),
            Moq.Mock.Of<IPremiumBotService>(),
            Moq.Mock.Of<IObjectMessageSender>(),
            privacyAppService.Object,
            Moq.Mock.Of<IMessageEffectAppService>(),
            NullLogger<SendMessageHandler>.Instance,
            Moq.Mock.Of<IBotBroadcastLimiter>());

        var ex = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateRequestInput(UserA),
            new MyTelegram.Schema.Messages.RequestSendMessage
            {
                Peer = new TInputPeerUser { UserId = UserD },
                Message = "cross-chat reply attempt",
                RandomId = 777777L,
                AllowPaidStars = 50,
                ReplyTo = new TInputReplyToMessage
                {
                    ReplyToPeerId = new TInputPeerChannel { ChannelId = ChannelId },
                    ReplyToMsgId = 5
                }
            }));

        ex.RpcError.ShouldBe(RpcErrors.RpcErrors400.ChatForwardsRestricted);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserA)).ShouldBe(100);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserD)).ShouldBe(0);

        var txCount = await mongo.Database.GetCollection<BsonDocument>("star-transactions")
            .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty);
        txCount.ShouldBe(0);

        var revCount = await mongo.Database.GetCollection<BsonDocument>("paid_messages_revenue")
            .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty);
        revCount.ShouldBe(0);
    }

    [RequiresMongoDbFact]
    public async Task ToggleNoForwardsHandler_PrivateChat_PremiumCheck_Does_Not_Burn_RequestMsgId_And_PeerOwned_Rejects_Expired()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var privateNoForwards = new PrivateChatNoForwardsService(mongo.Database);

        var callerReadModel = new Mock<IUserReadModel>();
        callerReadModel.SetupGet(x => x.UserId).Returns(UserA);
        callerReadModel.SetupGet(x => x.Premium).Returns(false);
        callerReadModel.SetupGet(x => x.IsDeleted).Returns(false);

        var peerReadModel = new Mock<IUserReadModel>();
        peerReadModel.SetupGet(x => x.UserId).Returns(UserB);
        peerReadModel.SetupGet(x => x.Bot).Returns(false);
        peerReadModel.SetupGet(x => x.Support).Returns(false);
        peerReadModel.SetupGet(x => x.IsDeleted).Returns(false);

        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(x => x.GetAsync((long?)UserA)).ReturnsAsync(callerReadModel.Object);
        userAppService.Setup(x => x.GetAsync((long?)UserB)).ReturnsAsync(peerReadModel.Object);

        const int reqMsgId = 321;
        var reqMsg = new Mock<IMessageReadModel>();
        reqMsg.SetupGet(x => x.ToPeerType).Returns(PeerType.User);
        reqMsg.SetupGet(x => x.ToPeerId).Returns(UserB);
        reqMsg.SetupGet(x => x.Out).Returns(false);
        reqMsg.SetupGet(x => x.SendMessageType).Returns(SendMessageType.MessageService);
        reqMsg.SetupGet(x => x.Date).Returns((int)DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 10);
        reqMsg.SetupGet(x => x.MessageAction).Returns(new TMessageActionNoForwardsRequest
        {
            Expired = false,
            PrevValue = true,
            NewValue = false
        });

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor
            .Setup(x => x.ProcessAsync(It.Is<GetUserByIdQuery>(q => q.UserId == UserA), It.IsAny<CancellationToken>()))
            .ReturnsAsync(callerReadModel.Object);
        queryProcessor
            .Setup(x => x.ProcessAsync(It.Is<GetUserByIdQuery>(q => q.UserId == UserB), It.IsAny<CancellationToken>()))
            .ReturnsAsync(peerReadModel.Object);
        queryProcessor
            .Setup(x => x.ProcessAsync(It.Is<GetMessageByIdQuery>(q => q.Id == MessageId.Create(UserA, reqMsgId).Value), It.IsAny<CancellationToken>()))
            .ReturnsAsync(reqMsg.Object);

        var handler = new ToggleNoForwardsHandler(
            Moq.Mock.Of<ICommandBus>(),
            new PeerHelper(),
            Moq.Mock.Of<IMessageAppService>(),
            mongo.Database,
            privateNoForwards,
            Moq.Mock.Of<IAccessHashHelper2>(),
            Moq.Mock.Of<IChannelAppService>(),
            userAppService.Object,
            queryProcessor.Object,
            Moq.Mock.Of<IRandomHelper>());

        // 1. Chat is unprotected and non-Premium UserA refuses request_msg_id (enabled=true):
        //    must fail with 403 PREMIUM_ACCOUNT_REQUIRED WITHOUT claiming/burning reqMsgId.
        var premiumEx = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateRequestInput(UserA),
            new RequestToggleNoForwards
            {
                Peer = new TInputPeerUser { UserId = UserB },
                Enabled = true,
                RequestMsgId = reqMsgId
            }));
        premiumEx.RpcError.ShouldBe(RpcErrors.RpcErrors403.PremiumAccountRequired);

        var claimedCount = await mongo.Database.GetCollection<BsonDocument>("private_chat_noforwards_consumed_requests")
            .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty);
        claimedCount.ShouldBe(0);

        // 2. Now UserB enables protection (peer owns protection). UserA trying to answer old reqMsgId gets 400 REQUEST_MSG_EXPIRED.
        await privateNoForwards.SetEnabledAsync(UserB, UserA, enabled: true, now: (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var expiredEx = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateRequestInput(UserA),
            new RequestToggleNoForwards
            {
                Peer = new TInputPeerUser { UserId = UserB },
                Enabled = false,
                RequestMsgId = reqMsgId
            }));
        expiredEx.RpcError.Message.ShouldBe("REQUEST_MSG_EXPIRED");
    }

    [RequiresMongoDbFact]
    public async Task ToggleNoForwardsHandler_Rejects_Deleted_TargetUser_Via_GetUserByIdQuery_Even_If_Cache_Is_Stale()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var privateNoForwards = new PrivateChatNoForwardsService(mongo.Database);

        var staleCachedTarget = new Mock<IUserReadModel>();
        staleCachedTarget.SetupGet(x => x.UserId).Returns(UserB);
        staleCachedTarget.SetupGet(x => x.IsDeleted).Returns(false);

        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(x => x.GetAsync(UserB)).ReturnsAsync(staleCachedTarget.Object);
        userAppService.Setup(x => x.GetAsync((long?)UserB)).ReturnsAsync(staleCachedTarget.Object);

        var freshDeletedTarget = new Mock<IUserReadModel>();
        freshDeletedTarget.SetupGet(x => x.UserId).Returns(UserB);
        freshDeletedTarget.SetupGet(x => x.IsDeleted).Returns(true);

        var callerReadModel = new Mock<IUserReadModel>();
        callerReadModel.SetupGet(x => x.UserId).Returns(UserA);
        callerReadModel.SetupGet(x => x.Premium).Returns(true);
        callerReadModel.SetupGet(x => x.IsDeleted).Returns(false);

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor
            .Setup(x => x.ProcessAsync(It.Is<GetUserByIdQuery>(q => q.UserId == UserB), It.IsAny<CancellationToken>()))
            .ReturnsAsync(freshDeletedTarget.Object);
        queryProcessor
            .Setup(x => x.ProcessAsync(It.Is<GetUserByIdQuery>(q => q.UserId == UserA), It.IsAny<CancellationToken>()))
            .ReturnsAsync(callerReadModel.Object);

        var handler = new ToggleNoForwardsHandler(
            Moq.Mock.Of<ICommandBus>(),
            new PeerHelper(),
            Moq.Mock.Of<IMessageAppService>(),
            mongo.Database,
            privateNoForwards,
            Moq.Mock.Of<IAccessHashHelper2>(),
            Moq.Mock.Of<IChannelAppService>(),
            userAppService.Object,
            queryProcessor.Object,
            Moq.Mock.Of<IRandomHelper>());

        var ex = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateRequestInput(UserA),
            new RequestToggleNoForwards
            {
                Peer = new TInputPeerUser { UserId = UserB },
                Enabled = true
            }));

        ex.RpcError.ShouldBe(RpcErrors.RpcErrors400.InputUserDeactivated);
    }

    [RequiresMongoDbFact]
    public async Task ForwardMessagesHandler_NonExistentMessageIds_Throws_MessageIdInvalid_Before_Stars_Deduction()
    {
        using var mongo = EmbeddedMongoServer.Start();
        await StarsBalanceHelper.AddBalanceAsync(mongo.Database, UserA, 100);

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor
            .Setup(x => x.ProcessAsync(It.IsAny<GetMessagesQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        queryProcessor
            .Setup(x => x.ProcessAsync(It.Is<GetGlobalPrivacySettingsQuery>(q => q.UserId == UserD), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GlobalPrivacySettings(false, false, false, false, false, NoncontactPeersPaidStars: 50));

        var userAppService = new Mock<IUserAppService>();
        var targetUserD = new Mock<IUserReadModel>();
        targetUserD.SetupGet(x => x.UserId).Returns(UserD);
        targetUserD.SetupGet(x => x.IsDeleted).Returns(false);
        userAppService.Setup(x => x.GetAsync(UserD)).ReturnsAsync(targetUserD.Object);

        var handler = new ForwardMessagesHandler(
            new Mock<ICommandBus>(MockBehavior.Strict).Object,
            new PeerHelper(),
            Moq.Mock.Of<IChannelAppService>(),
            Moq.Mock.Of<IMessageAppService>(),
            queryProcessor.Object,
            mongo.Database,
            Moq.Mock.Of<IObjectMessageSender>(),
            Moq.Mock.Of<IMessageEncryptionHelper>(),
            Moq.Mock.Of<IBlockCacheAppService>(),
            Moq.Mock.Of<IPrivacyAppService>(),
            userAppService.Object,
            Moq.Mock.Of<IMessageEffectAppService>(),
            Moq.Mock.Of<ITopPeerUsageRecorder>(),
            Moq.Mock.Of<IBotBroadcastLimiter>(),
            new PrivateChatNoForwardsService(mongo.Database),
            Moq.Mock.Of<IBoostService>());

        var ex = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateRequestInput(UserA),
            new MyTelegram.Schema.Messages.RequestForwardMessages
            {
                FromPeer = new TInputPeerUser { UserId = UserB },
                ToPeer = new TInputPeerUser { UserId = UserD },
                Id = [999001, 999002],
                RandomId = [2001L, 2002L],
                AllowPaidStars = 50
            }));

        ex.RpcError.ShouldBe(RpcErrors.RpcErrors400.MessageIdInvalid);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserA)).ShouldBe(100);
        (await StarsBalanceHelper.GetBalanceAsync(mongo.Database, UserD)).ShouldBe(0);

        var txCount = await mongo.Database.GetCollection<BsonDocument>("star-transactions")
            .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty);
        txCount.ShouldBe(0);
    }

    private static MessageAppService CreateMessageAppService(
        IQueryProcessor? queryProcessor = null,
        ICommandBus? commandBus = null,
        IUserAppService? userAppService = null,
        IPrivacyAppService? privacyAppService = null,
        IContactAppService? contactAppService = null,
        IIdGenerator? idGenerator = null,
        IPrivateChatNoForwardsService? privateChatNoForwardsService = null,
        IMessageEntityService? messageEntityService = null)
    {
        var options = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        options.Setup(x => x.CurrentValue).Returns(new MyTelegramMessengerServerOptions());

        return new MessageAppService(
            Moq.Mock.Of<IUrlAuthService>(),
            queryProcessor ?? Moq.Mock.Of<IQueryProcessor>(),
            commandBus ?? Moq.Mock.Of<ICommandBus>(),
            Moq.Mock.Of<IObjectMapper>(),
            new PeerHelper(),
            Moq.Mock.Of<IPhotoAppService>(),
            Moq.Mock.Of<IChannelAppService>(),
            userAppService ?? Moq.Mock.Of<IUserAppService>(),
            privacyAppService ?? Moq.Mock.Of<IPrivacyAppService>(),
            contactAppService ?? Moq.Mock.Of<IContactAppService>(),
            Moq.Mock.Of<IOffsetHelper>(),
            Moq.Mock.Of<IDataEncryptionHelper>(),
            options.Object,
            idGenerator ?? Moq.Mock.Of<IIdGenerator>(),
            privateChatNoForwardsService ?? Moq.Mock.Of<IPrivateChatNoForwardsService>(),
            Moq.Mock.Of<IObjectMessageSender>(),
            Moq.Mock.Of<IScheduledMessageStore>(),
            Moq.Mock.Of<IVideoProcessingService>(),
            messageEntityService ?? Moq.Mock.Of<IMessageEntityService>(),
            Moq.Mock.Of<IQuickReplyService>(),
            Moq.Mock.Of<IBoostService>(),
            Moq.Mock.Of<ISlowModeTracker>());
    }

    private static MessageItem CreateRequestServiceMessageItem(long ownerPeerId, long senderUserId, int msgId, bool isOut)
    {
        return new MessageItem(
            OwnerPeer: new Peer(PeerType.User, ownerPeerId),
            ToPeer: new Peer(PeerType.User, ownerPeerId == senderUserId ? UserB : senderUserId),
            SenderPeer: new Peer(PeerType.User, senderUserId),
            SenderUserId: senderUserId,
            MessageId: msgId,
            Message: string.Empty,
            Date: 1_700_000_000,
            RandomId: 123456L + msgId,
            IsOut: isOut,
            SendMessageType: SendMessageType.MessageService,
            MessageType: MessageType.Text,
            MessageSubType: MessageSubType.Normal,
            MessageAction: new TMessageActionNoForwardsRequest
            {
                Expired = false,
                PrevValue = true,
                NewValue = false
            },
            MessageActionType: MessageActionType.NoForwardsRequest);
    }

    private static IRequestInput CreateRequestInput(long userId)
    {
        return new RequestInput(
            "conn-challenger",
            MyTelegram.Abstractions.ConnectionType.Generic,
            Guid.NewGuid(),
            0u,
            ReqMsgId: 9001L,
            SeqNumber: 1,
            UserId: userId,
            AuthKeyId: 111L,
            PermAuthKeyId: 222L,
            Layer: 222,
            Date: DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            DeviceType.Android,
            "127.0.0.1",
            SessionId: 333L,
            AccessHashKeyId: 0L);
    }

    private static RequestInfo CreateRequestInfo(long userId)
    {
        return new RequestInfo(
            "conn-challenger",
            333L,
            9001L,
            userId,
            0L,
            111L,
            222L,
            Guid.NewGuid(),
            222,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            DeviceType.Android);
    }

    private sealed class SingleHandlerHelper(uint constructorId, IObjectHandler handler) : IHandlerHelper
    {
        public void InitAllHandlers()
        {
        }

        public bool TryGetHandler(uint objectId, [NotNullWhen(true)] out IObjectHandler? handlerOut)
        {
            if (objectId == constructorId)
            {
                handlerOut = handler;
                return true;
            }

            handlerOut = null;
            return false;
        }

        public bool TryGetHandlerName(uint objectId, [NotNullWhen(true)] out string? handlerName)
        {
            if (objectId == constructorId)
            {
                handlerName = handler.GetType().FullName!;
                return true;
            }

            handlerName = null;
            return false;
        }

        public bool TryGetHandlerShortName(uint objectId, [NotNullWhen(true)] out string? handlerShortName)
        {
            if (objectId == constructorId)
            {
                handlerShortName = handler.GetType().Name;
                return true;
            }

            handlerShortName = null;
            return false;
        }

        public string GetHandlerFullName(IObject requestData) => requestData.GetType().FullName ?? string.Empty;
    }

    private class RedisStringSetTrueProxy : System.Reflection.DispatchProxy
    {
        public static IDatabase Create() => Create<IDatabase, RedisStringSetTrueProxy>();

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IDatabaseAsync.StringSetAsync)
                || targetMethod?.Name == nameof(IDatabaseAsync.KeyDeleteAsync))
            {
                return Task.FromResult(true);
            }

            throw new NotSupportedException($"Unexpected Redis call: {targetMethod?.Name}");
        }
    }
}
