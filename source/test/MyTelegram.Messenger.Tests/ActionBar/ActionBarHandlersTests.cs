using System.Text;
using EventFlow;
using EventFlow.Aggregates;
using EventFlow.Queries;
using EventFlow.ReadStores;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Moq;
using MyTelegram.Converters.TLObjects.Interfaces;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Contact;
using MyTelegram.Domain.Aggregates.Dialog;
using MyTelegram.Domain.Aggregates.PeerSetting;
using MyTelegram.Domain.Aggregates.User;
using MyTelegram.Domain.Shared;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Account;
using MyTelegram.Messenger.Handlers.LatestLayer.Contacts;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.QueryServer.DomainEventHandlers;
using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Feed;
using MyTelegram.Messenger.Services.Documents;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Privacy;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Impl;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Account;
using MyTelegram.Schema.Channels;
using MyTelegram.Schema.Contacts;
using MyTelegram.Schema.Messages;
using MyTelegram.Services.Services;
using MyTelegram.Services.TLObjectConverters;
using Shouldly;
using TPeerSettings = MyTelegram.Schema.TPeerSettings;

namespace MyTelegram.Messenger.Tests.ActionBar;

/// <summary>
/// Unit tests for Action Bar handlers, domain/read-model bug fixes, auto-archive regression,
/// sponsored messages, and Haversine geo distance.
/// </summary>
public class ActionBarHandlersTests
{
    private const long SelfId = 2_010_100;
    private const long PeerId = 2_010_200;
    private const long ChannelId = 800_000_300_001;
    private const long BotId = MyTelegramConsts.BotUserInitId + 55;

    private static T Unwrap<T>(IObject? obj) where T : class
    {
        var inner = obj is TRpcResult rpc ? rpc.Result : obj;
        return inner.ShouldBeOfType<T>();
    }

    private static IRequestInput Input(long userId = SelfId, long authKeyId = 42L)
    {
        var mock = new Mock<IRequestInput>(MockBehavior.Loose);
        mock.SetupGet(x => x.UserId).Returns(userId);
        mock.SetupGet(x => x.PermAuthKeyId).Returns(authKeyId);
        mock.SetupGet(x => x.AuthKeyId).Returns(authKeyId);
        mock.SetupGet(x => x.Layer).Returns(222);
        mock.SetupGet(x => x.ReqMsgId).Returns(999L);
        return mock.Object;
    }

    [Fact]
    public async Task GetPeerSettingsHandler_RejectsMonoforum_AndDeletedChannel()
    {
        var peerSettingsService = new Mock<IPeerSettingsService>(MockBehavior.Loose);
        var channelApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        var userApp = new Mock<IUserAppService>(MockBehavior.Loose);

        var monoforum = new Mock<IChannelReadModel>(MockBehavior.Loose);
        monoforum.SetupGet(c => c.IsMonoforum).Returns(true);
        channelApp.Setup(c => c.GetAsync(ChannelId)).ReturnsAsync(monoforum.Object);

        var handler = new GetPeerSettingsHandler(
            peerSettingsService.Object,
            new PeerHelper(),
            channelApp.Object,
            userApp.Object,
            Mock.Of<IAccessHashHelper2>());

        var ex = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(), new RequestGetPeerSettings
        {
            Peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 1 }
        }));
        ex.RpcError.Message.ShouldBe("CHANNEL_MONOFORUM_UNSUPPORTED");

        channelApp.Setup(c => c.GetAsync(ChannelId)).ReturnsAsync((IChannelReadModel?)null);
        var ex2 = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(), new RequestGetPeerSettings
        {
            Peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 1 }
        }));
        ex2.RpcError.Message.ShouldBe("CHANNEL_INVALID");
    }

    [Fact]
    public async Task HidePeerSettingsBarHandler_PersistsHiddenAndPushesUpdate()
    {
        var cmdBus = new Mock<ICommandBus>(MockBehavior.Loose);
        var stateStore = new Mock<IPeerSettingsStateStore>(MockBehavior.Loose);
        var peerSettingsService = new Mock<IPeerSettingsService>(MockBehavior.Loose);
        var userApp = new Mock<IUserAppService>(MockBehavior.Loose);
        userApp.Setup(u => u.GetAsync(PeerId)).ReturnsAsync(Mock.Of<IUserReadModel>());

        var handler = new HidePeerSettingsBarHandler(
            new PeerHelper(),
            Mock.Of<IAccessHashHelper2>(),
            userApp.Object,
            Mock.Of<IChannelAppService>(),
            stateStore.Object,
            peerSettingsService.Object,
            cmdBus.Object);

        var res = await handler.HandleAsync(Input(), new RequestHidePeerSettingsBar
        {
            Peer = new TInputPeerUser { UserId = PeerId, AccessHash = 1 }
        });

        Unwrap<TBoolTrue>(res);
        stateStore.Verify(s => s.MarkBarHiddenAsync(SelfId, It.Is<Peer>(p => p.PeerId == PeerId), It.IsAny<int>()), Times.Once);
        cmdBus.Verify(b => b.PublishAsync(It.IsAny<HidePeerSettingsBarCommand>(), It.IsAny<CancellationToken>()), Times.Once);
        peerSettingsService.Verify(s => s.PushUpdateAsync(SelfId, It.Is<Peer>(p => p.PeerId == PeerId), 42L, 222), Times.Once);
    }

    [Fact]
    public async Task ReportPeerHandler_MarksGeoReportedOnGeoIrrelevant_AndSpamReportedOnSpam()
    {
        var stateStore = new Mock<IPeerSettingsStateStore>(MockBehavior.Loose);
        var peerSettingsService = new Mock<IPeerSettingsService>(MockBehavior.Loose);
        var ch = new Mock<IChannelReadModel>(MockBehavior.Loose);
        var chApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        chApp.Setup(c => c.GetAsync(ChannelId)).ReturnsAsync(ch.Object);
        var userApp = new Mock<IUserAppService>(MockBehavior.Loose);
        userApp.Setup(u => u.GetAsync(PeerId)).ReturnsAsync(Mock.Of<IUserReadModel>());

        var handler = new ReportPeerHandler(
            new PeerHelper(),
            Mock.Of<IAccessHashHelper2>(),
            userApp.Object,
            chApp.Object,
            stateStore.Object,
            peerSettingsService.Object,
            NullLogger<ReportPeerHandler>.Instance);

        await handler.HandleAsync(Input(), new RequestReportPeer
        {
            Peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 1 },
            Reason = new TInputReportReasonGeoIrrelevant(),
            Message = "Wrong location"
        });
        stateStore.Verify(s => s.MarkGeoReportedAsync(SelfId, It.Is<Peer>(p => p.PeerId == ChannelId), It.IsAny<int>()), Times.Once);
        stateStore.Verify(s => s.SaveReportAsync(SelfId, It.Is<Peer>(p => p.PeerId == ChannelId), nameof(TInputReportReasonGeoIrrelevant), "Wrong location", It.IsAny<int>()), Times.Once);

        await handler.HandleAsync(Input(), new RequestReportPeer
        {
            Peer = new TInputPeerUser { UserId = PeerId, AccessHash = 1 },
            Reason = new TInputReportReasonSpam(),
            Message = "Spam"
        });
        stateStore.Verify(s => s.MarkSpamReportedAsync(SelfId, It.Is<Peer>(p => p.PeerId == PeerId), It.IsAny<int>()), Times.Once);
        peerSettingsService.Verify(s => s.PushUpdateAsync(SelfId, It.Is<Peer>(p => p.PeerId == PeerId), 42L, 222), Times.Once);
    }

    [Fact]
    public async Task AcceptContactHandler_ThrowsContactReqMissing_WhenNoPendingRequest()
    {
        var qp = new Mock<IQueryProcessor>(MockBehavior.Loose);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetContactListBySelfIdAndTargetUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IContactReadModel>());
        var userApp = new Mock<IUserAppService>(MockBehavior.Loose);
        var target = new Mock<IUserReadModel>(MockBehavior.Loose);
        target.SetupGet(u => u.UserId).Returns(PeerId);
        target.SetupGet(u => u.FirstName).Returns("Bob");
        userApp.Setup(u => u.GetAsync(PeerId)).ReturnsAsync(target.Object);

        var handler = new AcceptContactHandler(
            Mock.Of<ICommandBus>(),
            qp.Object,
            Mock.Of<IAccessHashHelper2>(),
            userApp.Object,
            Mock.Of<IUserConverterService>(),
            new PeerHelper(),
            Mock.Of<IPrivacyService>(),
            Mock.Of<IPeerSettingsStateStore>(),
            Mock.Of<IPeerSettingsService>(),
            Mock.Of<IObjectMessageSender>());

        var ex = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(), new RequestAcceptContact
        {
            Id = new TInputUser { UserId = PeerId, AccessHash = 1 }
        }));
        ex.RpcError.Message.ShouldBe("CONTACT_REQ_MISSING");
    }

    [Fact]
    public async Task AcceptContactHandler_SharesPhoneAndPreservesExistingContact()
    {
        var qp = new Mock<IQueryProcessor>(MockBehavior.Loose);
        var myContact = new Mock<IContactReadModel>(MockBehavior.Loose);
        myContact.SetupGet(c => c.SelfUserId).Returns(SelfId);
        myContact.SetupGet(c => c.TargetUserId).Returns(PeerId);
        var targetContact = new Mock<IContactReadModel>(MockBehavior.Loose);
        targetContact.SetupGet(c => c.SelfUserId).Returns(PeerId);
        targetContact.SetupGet(c => c.TargetUserId).Returns(SelfId);
        targetContact.SetupGet(c => c.Phone).Returns(string.Empty);
        qp.Setup(q => q.ProcessAsync(It.IsAny<GetContactListBySelfIdAndTargetUserIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([myContact.Object, targetContact.Object]);

        var selfUser = new Mock<IUserReadModel>(MockBehavior.Loose);
        selfUser.SetupGet(u => u.UserId).Returns(SelfId);
        selfUser.SetupGet(u => u.PhoneNumber).Returns("79991112233");
        var targetUser = new Mock<IUserReadModel>(MockBehavior.Loose);
        targetUser.SetupGet(u => u.UserId).Returns(PeerId);
        targetUser.SetupGet(u => u.FirstName).Returns("Bob");
        var userApp = new Mock<IUserAppService>(MockBehavior.Loose);
        userApp.Setup(u => u.GetAsync(SelfId)).ReturnsAsync(selfUser.Object);
        userApp.Setup(u => u.GetAsync(PeerId)).ReturnsAsync(targetUser.Object);

        var privacyService = new Mock<IPrivacyService>(MockBehavior.Loose);
        privacyService.Setup(p => p.AddUserAllowExceptionAsync(SelfId, PrivacyType.PhoneNumber, PeerId))
            .ReturnsAsync([new TPrivacyValueAllowUsers { Users = [PeerId] }]);
        var stateStore = new Mock<IPeerSettingsStateStore>(MockBehavior.Loose);
        stateStore.Setup(s => s.GetAsync(SelfId, It.IsAny<Peer>()))
            .ReturnsAsync(new PeerSettingsStateDocument { ShareContactPending = true });
        var peerSettingsService = new Mock<IPeerSettingsService>(MockBehavior.Loose);
        peerSettingsService.Setup(s => s.BuildAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<Peer>(), 222))
            .ReturnsAsync(new PeerSettingsResult(new TPeerSettings(), [], []));
        var userConverter = new Mock<IUserConverterService>(MockBehavior.Loose);
        userConverter.Setup(u => u.GetUserAsync(It.IsAny<IRequestWithAccessHashKeyId>(), PeerId, false, false))
            .ReturnsAsync(new TUser { Id = PeerId, FirstName = "Custom Name" });
        var sender = new Mock<IObjectMessageSender>(MockBehavior.Loose);
        var cmdBus = new Mock<ICommandBus>(MockBehavior.Loose);

        var handler = new AcceptContactHandler(
            cmdBus.Object,
            qp.Object,
            Mock.Of<IAccessHashHelper2>(),
            userApp.Object,
            userConverter.Object,
            new PeerHelper(),
            privacyService.Object,
            stateStore.Object,
            peerSettingsService.Object,
            sender.Object);

        var result = await handler.HandleAsync(Input(), new RequestAcceptContact
        {
            Id = new TInputUser { UserId = PeerId, AccessHash = 1 }
        });

        var updates = Unwrap<TUpdates>(result);
        updates.Updates.ShouldContain(u => u is TUpdatePeerSettings);
        // Should NOT overwrite existing contact via AddContactCommand
        cmdBus.Verify(c => c.PublishAsync(It.IsAny<AddContactCommand>(), It.IsAny<CancellationToken>()), Times.Never);
        privacyService.Verify(p => p.AddUserAllowExceptionAsync(SelfId, PrivacyType.PhoneNumber, PeerId), Times.Once);
        stateStore.Verify(s => s.MarkShareContactAcceptedAsync(SelfId, PeerId, It.IsAny<int>()), Times.Once);
        sender.Verify(s => s.PushMessageToPeerAsync(
            It.Is<Peer>(p => p.PeerId == PeerId),
            It.Is<TUpdateShort>(u => u.Update is TUpdateUserPhone),
            It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<long?>(),
            It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()), Times.Once);
    }

    [Fact]
    public async Task AutoArchiveNonContact_Regression_DoesNotArchiveOneWayContact_AndArchivesStranger()
    {
        var privacyApp = new Mock<IPrivacyAppService>(MockBehavior.Loose);
        privacyApp.Setup(p => p.GetGlobalPrivacySettingsAsync(SelfId))
            .ReturnsAsync(new GlobalPrivacySettingsCacheItem(ArchiveAndMuteNewNoncontactPeers: true, false, false, false, false, null));

        var contactApp = new Mock<IContactAppService>(MockBehavior.Loose);
        var userApp = new Mock<IUserAppService>(MockBehavior.Loose);
        userApp.Setup(u => u.GetAsync(PeerId)).ReturnsAsync(Mock.Of<IUserReadModel>());
        var cmdBus = new Mock<ICommandBus>(MockBehavior.Loose);
        var stateStore = new Mock<IPeerSettingsStateStore>(MockBehavior.Loose);
        var peerSettingsService = new Mock<IPeerSettingsService>(MockBehavior.Loose);

        var handler = new AutoArchiveNonContactDomainEventHandler(
            Mock.Of<IObjectMessageSender>(),
            cmdBus.Object,
            Mock.Of<IIdGenerator>(),
            Mock.Of<IAckCacheService>(),
            privacyApp.Object,
            contactApp.Object,
            userApp.Object,
            stateStore.Object,
            peerSettingsService.Object);

        var ev = new InboxMessageReceivedEvent(
            RequestInfo.Empty, 1, SelfId, new Peer(PeerType.User, PeerId), isNewDialog: true);
        var domainEvent = new DomainEvent<DialogAggregate, DialogId, InboxMessageReceivedEvent>(
            ev, new Metadata(), DateTimeOffset.UtcNow, DialogId.Create(SelfId, PeerType.User, PeerId), 1);

        // Regression: sender IS in recipient's contacts (TargetUserIsMyContact) -> MUST NOT archive!
        contactApp.Setup(c => c.GetContactTypeAsync(SelfId, PeerId)).ReturnsAsync(ContactType.TargetUserIsMyContact);
        await handler.HandleAsync(domainEvent, CancellationToken.None);
        stateStore.Verify(s => s.MarkAutoarchivedAsync(It.IsAny<long>(), It.IsAny<Peer>(), It.IsAny<int>()), Times.Never);

        // Stranger who added recipient (ContactOfTargetUser, NOT in recipient's contacts) -> MUST archive!
        contactApp.Setup(c => c.GetContactTypeAsync(SelfId, PeerId)).ReturnsAsync(ContactType.ContactOfTargetUser);
        await handler.HandleAsync(domainEvent, CancellationToken.None);
        stateStore.Verify(s => s.MarkAutoarchivedAsync(SelfId, It.Is<Peer>(p => p.PeerId == PeerId), It.IsAny<int>()), Times.Once);
        peerSettingsService.Verify(p => p.PushUpdateAsync(SelfId, It.Is<Peer>(x => x.PeerId == PeerId), 0, 0), Times.Once);
    }

    [Fact]
    public async Task ToggleSponsoredMessages_RequiresPremium_AndPersistsViaService()
    {
        var userApp = new Mock<IUserAppService>(MockBehavior.Loose);
        var sponsored = new Mock<ISponsoredMessagesService>(MockBehavior.Loose);

        var nonPrem = new Mock<IUserReadModel>(MockBehavior.Loose);
        nonPrem.SetupGet(u => u.Premium).Returns(false);
        userApp.Setup(u => u.GetAsync(SelfId)).ReturnsAsync(nonPrem.Object);

        var handler = new ToggleSponsoredMessagesHandler(
            userApp.Object, sponsored.Object, NullLogger<ToggleSponsoredMessagesHandler>.Instance);

        var ex = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(Input(), new RequestToggleSponsoredMessages { Enabled = true }));
        ex.RpcError.ErrorCode.ShouldBe(403);
        ex.RpcError.Message.ShouldBe("PREMIUM_ACCOUNT_REQUIRED");

        var prem = new Mock<IUserReadModel>(MockBehavior.Loose);
        prem.SetupGet(u => u.Premium).Returns(true);
        userApp.Setup(u => u.GetAsync(SelfId)).ReturnsAsync(prem.Object);

        var res = await handler.HandleAsync(Input(), new RequestToggleSponsoredMessages { Enabled = true });
        Unwrap<TBoolTrue>(res);
        sponsored.Verify(s => s.SetSponsoredEnabledForUserAsync(SelfId, true), Times.Once);
    }

    [Fact]
    public async Task GetSponsoredMessages_ReturnsEmptyForPremiumDisabled_AndCampaignForBotWhenEnabled()
    {
        var userApp = new Mock<IUserAppService>(MockBehavior.Loose);
        var self = new Mock<IUserReadModel>(MockBehavior.Loose);
        self.SetupGet(u => u.Premium).Returns(true);
        var bot = new Mock<IUserReadModel>(MockBehavior.Loose);
        bot.SetupGet(u => u.Bot).Returns(true);
        userApp.Setup(u => u.GetAsync(SelfId)).ReturnsAsync(self.Object);
        userApp.Setup(u => u.GetAsync(BotId)).ReturnsAsync(bot.Object);

        var sponsored = new Mock<ISponsoredMessagesService>(MockBehavior.Loose);
        sponsored.Setup(s => s.GetActiveForPeerAsync(It.Is<Peer>(p => p.PeerId == BotId), It.IsAny<int>(), false, SelfId))
            .ReturnsAsync([new SponsoredMessageDocument
            {
                RandomId = [1, 2, 3, 4],
                Url = "https://example.com",
                Title = "Promo",
                Message = "Try this bot",
                ButtonText = "Open"
            }]);

        var handler = new GetSponsoredMessagesHandler(
            new PeerHelper(),
            Mock.Of<IAccessHashHelper2>(),
            userApp.Object,
            Mock.Of<IChannelAppService>(),
            Mock.Of<IQueryProcessor>(),
            sponsored.Object,
            Mock.Of<IPhotoAppService>(),
            Mock.Of<ILayeredService<IPhotoConverter>>(),
            Mock.Of<IDocumentReader>(),
            Mock.Of<IChatConverterService>(),
            Mock.Of<IUserConverterService>());

        // Premium user with sponsored disabled -> empty
        sponsored.Setup(s => s.IsSponsoredEnabledForUserAsync(SelfId)).ReturnsAsync(false);
        var emptyRes = await handler.HandleAsync(Input(), new RequestGetSponsoredMessages
        {
            Peer = new TInputPeerUser { UserId = BotId, AccessHash = 1 }
        });
        Unwrap<TSponsoredMessagesEmpty>(emptyRes);

        // Premium user with sponsored enabled -> returns campaign
        sponsored.Setup(s => s.IsSponsoredEnabledForUserAsync(SelfId)).ReturnsAsync(true);
        var activeRes = await handler.HandleAsync(Input(), new RequestGetSponsoredMessages
        {
            Peer = new TInputPeerUser { UserId = BotId, AccessHash = 1 }
        });
        var msgs = Unwrap<TSponsoredMessages>(activeRes);
        msgs.Messages.Count.ShouldBe(1);
        msgs.Messages[0].ShouldBeOfType<TSponsoredMessage>().Title.ShouldBe("Promo");
    }

    [Fact]
    public async Task ReportSponsoredMessage_TwoStepFlow_ReturnsOptionsThenReported()
    {
        var sponsored = new Mock<ISponsoredMessagesService>(MockBehavior.Loose);
        sponsored.Setup(s => s.ResolveActiveAdAsync(It.IsAny<byte[]>(), It.IsAny<int>()))
            .ReturnsAsync(new SponsoredAdResolution(SponsoredAdKind.Message, CanReport: true, IsActive: true));
        var handler = new ReportSponsoredMessageHandler(sponsored.Object, Mock.Of<IUserAppService>(),
            new MyTelegram.Messenger.Tests.Feed.EmptyFeedSponsoredStore());

        var step1 = await handler.HandleAsync(Input(), new RequestReportSponsoredMessage
        {
            RandomId = new byte[] { 1, 2, 3 },
            Option = ReadOnlyMemory<byte>.Empty
        });
        Unwrap<TSponsoredMessageReportResultChooseOption>(step1).Options.Count.ShouldBeGreaterThan(0);

        var step2 = await handler.HandleAsync(Input(), new RequestReportSponsoredMessage
        {
            RandomId = new byte[] { 1, 2, 3 },
            Option = Encoding.UTF8.GetBytes("spam")
        });
        Unwrap<TSponsoredMessageReportResultReported>(step2);
        sponsored.Verify(s => s.RecordReportAsync(SelfId, It.IsAny<byte[]>(), SponsoredAdKind.Message, "spam", true, It.IsAny<int>()), Times.Once);
    }

    [Fact]
    public void UserReadModel_TracksNameChangeDate_PreservesAbout_AndDoesNotClobberProfilePhotoOnFallback()
    {
        var rm = new UserReadModel();
        var ctx = Mock.Of<IReadModelContext>();
        var userId = UserId.Create(SelfId);
        var meta = new Metadata();

        rm.ApplyAsync(ctx, new DomainEvent<UserAggregate, UserId, UserCreatedEvent>(
            new UserCreatedEvent(RequestInfo.Empty, SelfId, 1, "79991112233", "Alice", "Smith", null, false, 180, DateTime.UtcNow, false),
            meta, DateTimeOffset.UtcNow, userId, 1), CancellationToken.None);
        rm.ApplyAsync(ctx, new DomainEvent<UserAggregate, UserId, UserProfileUpdatedEvent>(
            new UserProfileUpdatedEvent(RequestInfo.Empty, SelfId, "Alice", "Smith", "My bio", false, true),
            meta, DateTimeOffset.UtcNow, userId, 2), CancellationToken.None);

        // Name didn't change -> NameChangeDate stays null
        rm.NameChangeDate.ShouldBeNull();
        rm.About.ShouldBe("My bio");

        // Name changes with null About -> NameChangeDate set, About preserved!
        rm.ApplyAsync(ctx, new DomainEvent<UserAggregate, UserId, UserProfileUpdatedEvent>(
            new UserProfileUpdatedEvent(RequestInfo.Empty, SelfId, "Alicia", "Smith", null, true, false),
            meta, DateTimeOffset.UtcNow, userId, 3), CancellationToken.None);
        rm.NameChangeDate.ShouldNotBeNull();
        rm.About.ShouldBe("My bio");

        // Upload primary photo -> sets ProfilePhotoId and ProfilePhotoUpdateDate
        rm.ApplyAsync(ctx, new DomainEvent<UserAggregate, UserId, UserProfilePhotoUploadedEvent>(
            new UserProfilePhotoUploadedEvent(RequestInfo.Empty, 1001L, fallback: false, null, 1_720_000_000, SelfId),
            meta, DateTimeOffset.UtcNow, userId, 4), CancellationToken.None);
        rm.ProfilePhotoId.ShouldBe(1001L);
        rm.ProfilePhotoUpdateDate.ShouldBe(1_720_000_000);

        // Change fallback photo -> must NOT clobber primary ProfilePhotoId
        rm.ApplyAsync(ctx, new DomainEvent<UserAggregate, UserId, UserProfilePhotoChangedEvent>(
            new UserProfilePhotoChangedEvent(RequestInfo.Empty, SelfId, 2002L, fallback: true, isBot: false, date: 1_720_000_100),
            meta, DateTimeOffset.UtcNow, userId, 5), CancellationToken.None);
        rm.ProfilePhotoId.ShouldBe(1001L);
        rm.FallbackPhotoId.ShouldBe(2002L);
    }

    [Fact]
    public void PeerSettingsState_LoadSnapshot_RestoresHidePeerSettingsBar()
    {
        var state = new PeerSettingsState();
        state.LoadSnapshot(new PeerSettingsSnapshot(
            new MyTelegram.PeerSettings { AddContact = true }, hidePeerSettingsBar: true, ownerPeerId: SelfId, peerId: PeerId));

        state.HidePeerSettingsBar.ShouldBeTrue();
        state.OwnerPeerId.ShouldBe(SelfId);
        state.PeerId.ShouldBe(PeerId);
    }

    [Fact]
    public void GeoLocationService_ComputeDistanceMeters_IsAccurate()
    {
        GeoLocationService.ComputeDistanceMeters(55.7558, 37.6173, 55.7558, 37.6173).ShouldBe(0);
        // ~111.19 km per degree of latitude -> 0.001 deg ≈ 111 m
        var meters = GeoLocationService.ComputeDistanceMeters(55.7558, 37.6173, 55.7568, 37.6173);
        meters.ShouldBeInRange(105, 118);
    }
}
