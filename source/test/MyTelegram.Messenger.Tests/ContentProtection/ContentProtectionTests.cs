using EventFlow;
using EventFlow.Aggregates;
using EventFlow.Aggregates.ExecutionResults;
using EventFlow.Commands;
using EventFlow.Core;
using EventFlow.EventStores;
using EventFlow.Extensions;
using EventFlow.MongoDB.Extensions;
using EventFlow.Queries;
using EventFlow.Sagas;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Caching.Redis;
using MyTelegram.Converters.Responses;
using MyTelegram.Converters.Requests.LayerN.Messages;
using MyTelegram.Converters.TLObjects.Interfaces;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Dialog;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Domain.Aggregates.Temp;
using MyTelegram.Domain.Sagas;
using MyTelegram.Domain.Sagas.Events;
using MyTelegram.Domain.Sagas.Identities;
using MyTelegram.EventFlow.MongoDB;
using MyTelegram.EventFlow.MongoDB.Extensions;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Converters.ConverterServices.Messages;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Business;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Entities;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Scheduled;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Messenger.Services.VideoProcessing;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.ReadModel.MongoDB;
using MyTelegram.Schema;
using MyTelegram.Services.Services;
using MyTelegram.Services.TLObjectConverters;
using MyTelegram.TestBase;
using LayerNRequestToggleNoForwards = MyTelegram.Schema.Messages.LayerN.RequestToggleNoForwards;
using RequestToggleNoForwards = MyTelegram.Schema.Messages.RequestToggleNoForwards;

namespace MyTelegram.Messenger.Tests.ContentProtection;

public class ContentProtectionTests : MyTelegramTestBase
{
    private const long UserA = 2010001;
    private const long UserB = 2010002;
    private const long ChannelId = MyTelegramConsts.ChannelInitId + 55;

    [Fact]
    public void LayerN_ToggleNoForwardsConverter_Maps_Legacy_Request_With_Null_RequestMsgId()
    {
        var converter = new ToggleNoForwardsConverter();
        var peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 12345 };
        var legacy = new LayerNRequestToggleNoForwards
        {
            Peer = peer,
            Enabled = true
        };

        var converted = converter.ToLatestLayerData(Moq.Mock.Of<IRequestInput>(), legacy);

        converted.ShouldBeOfType<RequestToggleNoForwards>();
        converted.Peer.ShouldBeSameAs(peer);
        converted.Enabled.ShouldBeTrue();
        converted.RequestMsgId.ShouldBeNull();
    }

    [Fact]
    public void ObjectIdConsts_CommandServerHandlers_Includes_Both_ToggleNoForwards_Constructors()
    {
        ObjectIdConsts.CommandServerHandlers.TryGetValue(0xb11eafa2, out var legacyHandler).ShouldBeTrue();
        ObjectIdConsts.CommandServerHandlers.TryGetValue(0xb2081a35, out var latestHandler).ShouldBeTrue();
        legacyHandler.ShouldBe("ToggleNoForwardsHandler");
        latestHandler.ShouldBe("ToggleNoForwardsHandler");
    }

    [Fact]
    public void AppConfigHelper_Exposes_NoForwardsExpirePeriod_And_PmNoForwardsPromo()
    {
        var config = new AppConfigHelper().GetAppConfig().ShouldBeOfType<TJsonObject>();

        var expireEntry = config.Value.Single(v => v.Key == "no_forwards_request_expire_period");
        expireEntry.Value.ShouldBeOfType<TJsonNumber>().Value.ShouldBe(MyTelegramConsts.NoForwardsRequestExpirePeriod);
        MyTelegramConsts.NoForwardsRequestExpirePeriod.ShouldBe(86400);

        var promoEntry = config.Value.Single(v => v.Key == "premium_promo_order");
        var promoValues = promoEntry.Value.ShouldBeOfType<TJsonArray>().Value
            .OfType<TJsonString>()
            .Select(s => s.Value)
            .ToList();
        promoValues.ShouldContain("pm_noforwards");
    }

    [Fact]
    public void SendMessageConverterService_Creates_Full_Updates_For_Bot_Text_With_NoForwards()
    {
        var messageConverterService = new Mock<IMessageConverterService>();
        messageConverterService
            .Setup(x => x.ToMessage(
                It.IsAny<long>(),
                It.IsAny<MessageItem>(),
                It.IsAny<List<long>?>(),
                It.IsAny<bool>(),
                It.IsAny<int>()))
            .Returns((long _, MessageItem item, List<long>? _, bool _, int _) => new TMessage
            {
                Id = item.MessageId,
                Message = item.Message,
                Noforwards = item.NoForwards,
                PeerId = new TPeerUser { UserId = item.ToPeer.PeerId },
                Date = item.Date
            });

        var sut = new SendMessageConverterService(
            messageConverterService.Object,
            Moq.Mock.Of<IObjectMapper>(),
            NullLogger<SendMessageConverterService>.Instance);

        var baseItem = new MessageItem(
            OwnerPeer: new Peer(PeerType.User, UserA),
            ToPeer: new Peer(PeerType.User, UserB),
            SenderPeer: new Peer(PeerType.User, UserA),
            SenderUserId: UserA,
            MessageId: 10,
            Message: "protected bot text",
            Date: 1_700_000_000,
            RandomId: 999L,
            IsOut: true,
            SendMessageType: SendMessageType.Text,
            MessageType: MessageType.Text,
            MessageSubType: MessageSubType.Normal,
            NoForwards: true,
            Pts: 5);

        var outboxUpdates = sut.ToUpdates(
            new SendOutboxMessageCompletedSagaEvent(A<RequestInfo>() with { UserId = UserA }, [baseItem], null, false, false, []),
            layer: 222);

        var fullOutbox = outboxUpdates.ShouldBeOfType<TUpdates>();
        fullOutbox.Updates.OfType<TUpdateNewMessage>().ShouldHaveSingleItem()
            .Message.ShouldBeOfType<TMessage>().Noforwards.ShouldBeTrue();

        var inboxUpdates = sut.ToUpdates(
            new ReceiveInboxMessageCompletedSagaEvent([baseItem with { OwnerPeer = new Peer(PeerType.User, UserB), IsOut = false }], false, false));

        var fullInbox = inboxUpdates.ShouldBeOfType<TUpdates>();
        fullInbox.Updates.OfType<TUpdateNewMessage>().ShouldHaveSingleItem()
            .Message.ShouldBeOfType<TMessage>().Noforwards.ShouldBeTrue();

        var regularItem = baseItem with { NoForwards = false };
        var shortOutbox = sut.ToUpdates(
            new SendOutboxMessageCompletedSagaEvent(A<RequestInfo>() with { UserId = UserA }, [regularItem], null, false, false, []),
            layer: 222);
        shortOutbox.ShouldBeOfType<TUpdateShortSentMessage>();
    }

    [Fact]
    public async Task SendMessageSaga_Clones_InputReplyToMessage_When_Remapping_Inbox_ReplyToMsgId()
    {
        var idGen = new Mock<IIdGenerator>();
        idGen.Setup(x => x.NextIdAsync(IdType.MessageId, UserB, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(200);
        idGen.Setup(x => x.NextIdAsync(IdType.Pts, UserB, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(50);

        var saga = new SendMessageSaga(
            new SendMessageSagaId($"sendmessagesaga-{Guid.NewGuid()}"),
            Moq.Mock.Of<IEventStore>(),
            idGen.Object);

        var originalReplyTo = new TInputReplyToMessage
        {
            ReplyToMsgId = 10,
            ReplyToPeerId = null,
            QuoteText = "hello"
        };
        var outboxItem = new MessageItem(
            OwnerPeer: new Peer(PeerType.User, UserA),
            ToPeer: new Peer(PeerType.User, UserB),
            SenderPeer: new Peer(PeerType.User, UserA),
            SenderUserId: UserA,
            MessageId: 11,
            Message: "reply",
            Date: 1_700_000_000,
            RandomId: 123L,
            IsOut: true,
            InputReplyTo: originalReplyTo,
            ReplyToMsgItems: [new ReplyToMsgItem(UserB, 77)],
            Pts: 5);

        var requestInfo = A<RequestInfo>() with { UserId = UserA };
        var sagaContext = Moq.Mock.Of<ISagaContext>();

        var startedEvent = new DomainEvent<TempAggregate, TempId, SendMessageStartedEvent>(
            new SendMessageStartedEvent(requestInfo, [new SendMessageItem(outboxItem)], false, false, false),
            new Metadata { Timestamp = A<DateTimeOffset>(), SourceId = A<SourceId>(), EventId = A<EventId>() },
            A<DateTimeOffset>(),
            TempId.New,
            1);
        await saga.HandleAsync(startedEvent, sagaContext, CancellationToken.None);

        var outboxCreatedEvent = new DomainEvent<MessageAggregate, MessageId, OutboxMessageCreatedEvent>(
            new OutboxMessageCreatedEvent(requestInfo, outboxItem, null, outboxItem.ReplyToMsgItems, false, 1, null, null),
            new Metadata { Timestamp = A<DateTimeOffset>(), SourceId = A<SourceId>(), EventId = A<EventId>() },
            A<DateTimeOffset>(),
            MessageId.Create(UserA, 11),
            1);
        await saga.HandleAsync(outboxCreatedEvent, sagaContext, CancellationToken.None);

        var publishedCommands = new List<ICommand>();
        var commandBus = new Mock<ICommandBus>();
        commandBus
            .Setup(x => x.PublishAsync(It.IsAny<ICommand<MessageAggregate, MessageId, IExecutionResult>>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<MessageAggregate, MessageId, IExecutionResult>, CancellationToken>((cmd, _) => publishedCommands.Add(cmd))
            .ReturnsAsync(ExecutionResult.Success());
        commandBus
            .Setup(x => x.PublishAsync(It.IsAny<ICommand<DialogAggregate, DialogId, IExecutionResult>>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<DialogAggregate, DialogId, IExecutionResult>, CancellationToken>((cmd, _) => publishedCommands.Add(cmd))
            .ReturnsAsync(ExecutionResult.Success());

        await saga.PublishAsync(commandBus.Object, CancellationToken.None);

        var createInboxCommand = publishedCommands.OfType<CreateInboxMessageCommand>().ShouldHaveSingleItem();
        originalReplyTo.ReplyToMsgId.ShouldBe(10);
        createInboxCommand.InboxMessageItem.InputReplyTo.ShouldNotBeNull();
        ReferenceEquals(originalReplyTo, createInboxCommand.InboxMessageItem.InputReplyTo).ShouldBeFalse();
        var inboxReply = createInboxCommand.InboxMessageItem.InputReplyTo.ShouldBeOfType<TInputReplyToMessage>();
        inboxReply.ReplyToMsgId.ShouldBe(77);
        inboxReply.QuoteText.ShouldBe("hello");
    }

    [RequiresMongoDbFact]
    public async Task PrivateChatNoForwardsService_CanonicalPair_LegacyMigration_And_AtomicClaim()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var service = new PrivateChatNoForwardsService(mongo.Database);

        // 1. Canonical (min, max) storage
        await service.SetEnabledAsync(UserB, UserA, enabled: true, now: 1000);
        (await service.IsProtectedAsync(UserA, UserB)).ShouldBeTrue();
        (await service.IsProtectedAsync(UserB, UserA)).ShouldBeTrue();
        var stateAB = await service.GetStateAsync(UserA, UserB);
        var stateBA = await service.GetStateAsync(UserB, UserA);
        stateAB.ShouldBe(new PrivateChatNoForwardsState(true, UserB));
        stateBA.ShouldBe(new PrivateChatNoForwardsState(true, UserB));

        var rawDocs = await mongo.Database.GetCollection<BsonDocument>("private_chat_noforwards")
            .Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
        rawDocs.Count.ShouldBe(1);
        rawDocs[0]["UserId1"].ToInt64().ShouldBe(UserA);
        rawDocs[0]["UserId2"].ToInt64().ShouldBe(UserB);

        // Disable resets state and EnabledByUserId
        await service.SetEnabledAsync(UserB, UserA, enabled: false, now: 1005);
        (await service.GetStateAsync(UserA, UserB)).ShouldBe(new PrivateChatNoForwardsState(false, 0));

        // 2. Legacy backward-compatible read (earliest UpdatedAt wins) and cleanup on SetEnabledAsync
        var pairC = 2010010L;
        var pairD = 2010020L;
        var collection = mongo.Database.GetCollection<BsonDocument>("private_chat_noforwards");
        await collection.InsertManyAsync(
        [
            new BsonDocument
            {
                ["OwnerUserId"] = pairD,
                ["PeerUserId"] = pairC,
                ["Enabled"] = true,
                ["UpdatedAt"] = 500
            },
            new BsonDocument
            {
                ["OwnerUserId"] = pairC,
                ["PeerUserId"] = pairD,
                ["Enabled"] = true,
                ["UpdatedAt"] = 600
            }
        ]);

        var legacyState = await service.GetStateAsync(pairC, pairD);
        legacyState.ShouldBe(new PrivateChatNoForwardsState(true, pairD));

        await service.SetEnabledAsync(pairC, pairD, enabled: false, now: 700);
        (await service.GetStateAsync(pairC, pairD)).ShouldBe(new PrivateChatNoForwardsState(false, 0));
        var legacyRemaining = await collection.CountDocumentsAsync(new BsonDocument("UserId1", new BsonDocument("$exists", false)));
        legacyRemaining.ShouldBe(0);

        // 3. Atomic TryClaimRequestAsync
        (await service.TryClaimRequestAsync(UserA, requestMsgId: 55, now: 1200)).ShouldBeTrue();
        (await service.TryClaimRequestAsync(UserA, requestMsgId: 55, now: 1201)).ShouldBeFalse();
        (await service.TryClaimRequestAsync(UserA, requestMsgId: 56, now: 1201)).ShouldBeTrue();
        (await service.TryClaimRequestAsync(UserB, requestMsgId: 55, now: 1201)).ShouldBeTrue();
    }

    [RequiresMongoDbFact]
    public async Task MongoDbIndexesCreator_Tolerates_Legacy_Docs_And_Enforces_Canonical_Pair_Uniqueness()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var collection = mongo.Database.GetCollection<BsonDocument>("private_chat_noforwards");

        // Multiple legacy docs lack UserId1 (or have UserId1 = 0), which must not trip the partial unique index
        await collection.InsertManyAsync(
        [
            new BsonDocument { ["OwnerUserId"] = UserA, ["PeerUserId"] = UserB, ["Enabled"] = true, ["UpdatedAt"] = 100 },
            new BsonDocument { ["OwnerUserId"] = UserB, ["PeerUserId"] = UserA, ["Enabled"] = true, ["UpdatedAt"] = 200 },
            new BsonDocument { ["UserId1"] = 0L, ["UserId2"] = 0L, ["OwnerUserId"] = 2010030L, ["PeerUserId"] = 2010031L, ["Enabled"] = true, ["UpdatedAt"] = 300 }
        ]);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMongoDbContext>(new TestMongoDbContext(mongo.Database));
        services.AddReadModelMongoDbContext<TestMongoDbContext>();
        services.AddEventFlow(options =>
        {
            options.ConfigureMongoDb(mongo.Client, mongo.Database.DatabaseNamespace.DatabaseName);
            options.UseMongoDbEventStore();
            options.UseMongoDbSnapshotStore();
        });
        services.AddSingleton<MongoDbIndexesCreator>();

        using var provider = services.BuildServiceProvider();
        var indexesCreator = provider.GetRequiredService<MongoDbIndexesCreator>();
        await indexesCreator.CreateAllIndexesAsync();

        var indexes = await (await collection.Indexes.ListAsync()).ToListAsync();
        indexes.ShouldContain(i => i["name"].AsString == "idx_private_chat_noforwards_pair");

        // Inserting duplicate canonical pair (UserId1 > 0) must throw DuplicateKey
        await collection.InsertOneAsync(new BsonDocument { ["UserId1"] = UserA, ["UserId2"] = UserB, ["Enabled"] = true, ["UpdatedAt"] = 400 });
        var writeEx = await Should.ThrowAsync<MongoWriteException>(() =>
            collection.InsertOneAsync(new BsonDocument { ["UserId1"] = UserA, ["UserId2"] = UserB, ["Enabled"] = false, ["UpdatedAt"] = 500 }));
        writeEx.WriteError.Category.ShouldBe(ServerErrorCategory.DuplicateKey);
    }

    [Fact]
    public void MessageConverterService_AutoExpires_NoForwardsRequest_After_ExpirePeriod()
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var serviceConverter = new Mock<IMessageServiceConverter>();
        serviceConverter
            .Setup(x => x.ToMessage(It.IsAny<IMessageReadModel>()))
            .Returns((IMessageReadModel rm) => new TMessageService
            {
                Id = rm.MessageId,
                Date = rm.Date,
                PeerId = new TPeerUser { UserId = rm.ToPeerId },
                Action = new TMessageActionNoForwardsRequest
                {
                    Expired = false,
                    PrevValue = true,
                    NewValue = false
                }
            });

        var serviceLayered = new Mock<ILayeredService<IMessageServiceConverter>>();
        serviceLayered.Setup(x => x.GetConverter(It.IsAny<int>())).Returns(serviceConverter.Object);

        var options = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        options.Setup(x => x.CurrentValue).Returns(new MyTelegramMessengerServerOptions());

        var sut = new MessageConverterService(
            Moq.Mock.Of<IMessageMediaResponseService>(),
            Moq.Mock.Of<ILayeredService<IMessageConverter>>(),
            serviceLayered.Object,
            Moq.Mock.Of<ILayeredService<IMessageFwdHeaderConverter>>(),
            Moq.Mock.Of<ILayeredService<IPollConverter>>(),
            Moq.Mock.Of<IDataEncryptionHelper>(),
            options.Object,
            Moq.Mock.Of<IMongoDatabase>(),
            NullLogger<MessageConverterService>.Instance);

        var expiredReadModel = CreateServiceReadModel(date: now - MyTelegramConsts.NoForwardsRequestExpirePeriod);
        var expiredResult = sut.ToMessage(UserA, expiredReadModel).ShouldBeOfType<TMessageService>();
        expiredResult.Action.ShouldBeOfType<TMessageActionNoForwardsRequest>().Expired.ShouldBeTrue();

        var activeReadModel = CreateServiceReadModel(date: now - 3600);
        var activeResult = sut.ToMessage(UserA, activeReadModel).ShouldBeOfType<TMessageService>();
        activeResult.Action.ShouldBeOfType<TMessageActionNoForwardsRequest>().Expired.ShouldBeFalse();
    }

    [RequiresMongoDbFact]
    public async Task MediaHelper_SaveMediaAsync_Resolves_InputPeerSelf_And_Enforces_Story_NoForwards_And_Privacy()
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
                NoForwards = false
            },
            new StoryDocument
            {
                OwnerPeerId = UserB,
                OwnerPeerType = StoryHelper.PeerTypeUser,
                StoryId = 2,
                Date = 1_700_000_000,
                ExpireDate = 1_700_086_400,
                MediaType = StoryHelper.MediaTypePhoto,
                MediaFileId = 9002,
                NoForwards = true
            },
            new StoryDocument
            {
                OwnerPeerId = UserB,
                OwnerPeerType = StoryHelper.PeerTypeUser,
                StoryId = 3,
                Date = 1_700_000_000,
                ExpireDate = 1_700_086_400,
                MediaType = StoryHelper.MediaTypePhoto,
                MediaFileId = 9003,
                NoForwards = false,
                PrivacyRules = [new StoryPrivacyRule { Type = StoryPrivacyRuleType.DisallowAll }]
            }
        ]);

        var fileRefHelper = new Mock<IFileReferenceHelper>();
        fileRefHelper
            .Setup(x => x.Create(It.IsAny<AccessHashType>(), It.IsAny<long>()))
            .Returns([]);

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

        // 1. InputPeerSelf resolves to selfUserId
        var selfMedia = await mediaHelper.SaveMediaAsync(
            new TInputMediaStory { Peer = new TInputPeerSelf(), Id = 1 },
            UserA);
        var storyMedia = selfMedia.ShouldBeOfType<TMessageMediaStory>();
        storyMedia.Peer.ShouldBeOfType<TPeerUser>().UserId.ShouldBe(UserA);
        storyMedia.Id.ShouldBe(1);
        storyMedia.Story.ShouldBeOfType<TStoryItem>().Id.ShouldBe(1);

        // 2. Story with NoForwards = true throws 400 CHAT_FORWARDS_RESTRICTED
        var restrictedEx = await Should.ThrowAsync<RpcException>(() =>
            mediaHelper.SaveMediaAsync(
                new TInputMediaStory { Peer = new TInputPeerUser { UserId = UserB }, Id = 2 },
                UserA));
        restrictedEx.RpcError.ShouldBe(RpcErrors.RpcErrors400.ChatForwardsRestricted);

        // 3. Hidden story throws 400 STORY_ID_INVALID
        var hiddenEx = await Should.ThrowAsync<RpcException>(() =>
            mediaHelper.SaveMediaAsync(
                new TInputMediaStory { Peer = new TInputPeerUser { UserId = UserB }, Id = 3 },
                UserA));
        hiddenEx.RpcError.ShouldBe(RpcErrors.RpcErrors400.StoryIdInvalid);
    }

    [Fact]
    public async Task MessageAppService_ValidateReplyToAsync_Blocks_CrossChat_Replies_From_Protected_Chats_And_Messages()
    {
        var queryProcessor = new Mock<IQueryProcessor>();
        var privateNoForwards = new Mock<IPrivateChatNoForwardsService>();
        var options = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        options.Setup(x => x.CurrentValue).Returns(new MyTelegramMessengerServerOptions());

        var protectedChannel = new Mock<IChannelReadModel>();
        protectedChannel.SetupGet(x => x.NoForwards).Returns(true);
        var openChannelId = ChannelId + 1;
        var openChannel = new Mock<IChannelReadModel>();
        openChannel.SetupGet(x => x.NoForwards).Returns(false);

        queryProcessor
            .Setup(x => x.ProcessAsync(It.Is<GetChannelByIdQuery>(q => q.ChannelId == ChannelId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(protectedChannel.Object);
        queryProcessor
            .Setup(x => x.ProcessAsync(It.Is<GetChannelByIdQuery>(q => q.ChannelId == openChannelId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(openChannel.Object);

        var protectedBotMsg = new Mock<IMessageReadModel>();
        protectedBotMsg.SetupGet(x => x.NoForwards).Returns(true);
        var unprotectedMsg = new Mock<IMessageReadModel>();
        unprotectedMsg.SetupGet(x => x.NoForwards).Returns(false);

        queryProcessor
            .Setup(x => x.ProcessAsync(It.Is<GetMessageByIdQuery>(q => q.Id == MessageId.Create(openChannelId, 50).Value), It.IsAny<CancellationToken>()))
            .ReturnsAsync(protectedBotMsg.Object);
        queryProcessor
            .Setup(x => x.ProcessAsync(It.Is<GetMessageByIdQuery>(q => q.Id == MessageId.Create(openChannelId, 51).Value), It.IsAny<CancellationToken>()))
            .ReturnsAsync(unprotectedMsg.Object);

        privateNoForwards
            .Setup(x => x.IsProtectedAsync(UserA, UserB, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var sut = new MessageAppService(
            Moq.Mock.Of<MyTelegram.Messenger.Services.Bots.IUrlAuthService>(),
            queryProcessor.Object,
            Moq.Mock.Of<ICommandBus>(),
            Moq.Mock.Of<IObjectMapper>(),
            new PeerHelper(),
            Moq.Mock.Of<IPhotoAppService>(),
            Moq.Mock.Of<IChannelAppService>(),
            Moq.Mock.Of<IUserAppService>(),
            Moq.Mock.Of<IPrivacyAppService>(),
            Moq.Mock.Of<IContactAppService>(),
            Moq.Mock.Of<IOffsetHelper>(),
            Moq.Mock.Of<IDataEncryptionHelper>(),
            options.Object,
            Moq.Mock.Of<IIdGenerator>(),
            privateNoForwards.Object,
            Moq.Mock.Of<IObjectMessageSender>(),
            Moq.Mock.Of<IScheduledMessageStore>(),
            Moq.Mock.Of<IVideoProcessingService>(),
            Moq.Mock.Of<IMessageEntityService>(),
            Moq.Mock.Of<IQuickReplyService>(),
            Moq.Mock.Of<IBoostService>(),
            Moq.Mock.Of<ISlowModeTracker>());

        var destination = new Peer(PeerType.User, 2010099);

        // 1. Protected channel cross-chat reply -> 400 CHAT_FORWARDS_RESTRICTED
        var channelEx = await Should.ThrowAsync<RpcException>(() =>
            sut.ValidateReplyToAsync(UserA, destination, new TInputReplyToMessage
            {
                ReplyToPeerId = new TInputPeerChannel { ChannelId = ChannelId },
                ReplyToMsgId = 10
            }));
        channelEx.RpcError.ShouldBe(RpcErrors.RpcErrors400.ChatForwardsRestricted);

        // 2. Protected private chat cross-chat reply -> 400 CHAT_FORWARDS_RESTRICTED
        var pmEx = await Should.ThrowAsync<RpcException>(() =>
            sut.ValidateReplyToAsync(UserA, destination, new TInputReplyToMessage
            {
                ReplyToPeerId = new TInputPeerUser { UserId = UserB },
                ReplyToMsgId = 20
            }));
        pmEx.RpcError.ShouldBe(RpcErrors.RpcErrors400.ChatForwardsRestricted);

        // 3. Unprotected channel, but specific message has NoForwards = true -> 400 CHAT_FORWARDS_RESTRICTED
        var msgEx = await Should.ThrowAsync<RpcException>(() =>
            sut.ValidateReplyToAsync(UserA, destination, new TInputReplyToMessage
            {
                ReplyToPeerId = new TInputPeerChannel { ChannelId = openChannelId },
                ReplyToMsgId = 50
            }));
        msgEx.RpcError.ShouldBe(RpcErrors.RpcErrors400.ChatForwardsRestricted);

        // 4. Unprotected cross-chat reply succeeds
        await sut.ValidateReplyToAsync(UserA, destination, new TInputReplyToMessage
        {
            ReplyToPeerId = new TInputPeerChannel { ChannelId = openChannelId },
            ReplyToMsgId = 51
        });

        // 5. Same-chat reply to protected channel succeeds
        await sut.ValidateReplyToAsync(UserA, new Peer(PeerType.Channel, ChannelId), new TInputReplyToMessage
        {
            ReplyToPeerId = new TInputPeerChannel { ChannelId = ChannelId },
            ReplyToMsgId = 10
        });
    }

    private static IMessageReadModel CreateServiceReadModel(int date)
    {
        var readModel = new Mock<IMessageReadModel>();
        readModel.SetupGet(x => x.SendMessageType).Returns(SendMessageType.MessageService);
        readModel.SetupGet(x => x.MessageActionType).Returns(MessageActionType.NoForwardsRequest);
        readModel.SetupGet(x => x.Date).Returns(date);
        readModel.SetupGet(x => x.MessageId).Returns(100);
        readModel.SetupGet(x => x.OwnerPeerId).Returns(UserA);
        readModel.SetupGet(x => x.SenderPeerId).Returns(UserB);
        readModel.SetupGet(x => x.ToPeerType).Returns(PeerType.User);
        readModel.SetupGet(x => x.ToPeerId).Returns(UserB);
        readModel.SetupGet(x => x.MentionedUserIds).Returns((List<long>?)null);
        return readModel.Object;
    }

    private sealed class TestMongoDbContext(IMongoDatabase database) : IMongoDbContext
    {
        public IMongoDatabase GetDatabase() => database;
    }
}
