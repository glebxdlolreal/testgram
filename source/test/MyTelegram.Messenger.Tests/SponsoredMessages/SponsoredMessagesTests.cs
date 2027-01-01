using System.Reflection;
using System.Text;
using EventFlow;
using EventFlow.Queries;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Abstractions;
using MyTelegram.Converters.TLObjects.Interfaces;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Channel;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Domain.Aggregates.UserName;
using MyTelegram.Domain.Shared;
using MyTelegram.EventBus;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Converters.ConverterServices.Messages;
using MyTelegram.Messenger.Handlers.LatestLayer.Account;
using MyTelegram.Messenger.Handlers.LatestLayer.Channels;
using MyTelegram.Messenger.Handlers.LatestLayer.Contacts;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.QueryServer.EventHandlers;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Feed;
using MyTelegram.Messenger.Services.Documents;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Channels;
using MyTelegram.Schema.Contacts;
using MyTelegram.Schema.Messages;
using MyTelegram.Services.Services;
using MyTelegram.Services.TLObjectConverters;
using Shouldly;

namespace MyTelegram.Messenger.Tests.SponsoredMessages;

/// <summary>
/// Unit and MongoDB integration tests for the full Telegram Sponsored Messages surface:
/// channel/bot/video ads, SecretAdTestChannel, contacts.getSponsoredPeers, view/click/report flows
/// (AD_EXPIRED, multi-step options, AdsHidden, PREMIUM_ACCOUNT_REQUIRED, OPTION_INVALID),
/// channels.restrictSponsoredMessages, and CommandServer forwarding/dedup routing.
/// See https://corefork.telegram.org/api/sponsored-messages
/// </summary>
public class SponsoredMessagesTests
{
    private const long SelfId = 2_050_100;
    private const long BotId = MyTelegramConsts.BotUserInitId + 77;
    private const long OtherUserId = 2_050_200;
    private const long BroadcastId = 800_000_500_001;
    private const long SupergroupId = 800_000_500_002;
    private const long SecretTestChannelId = 800_000_500_003;

    private static RequestInput Input(long userId = SelfId) => new(
        ConnectionId: "conn",
        ConnectionType: ConnectionType.Generic,
        RequestId: Guid.NewGuid(),
        ObjectId: 0,
        ReqMsgId: 1001,
        SeqNumber: 1,
        UserId: userId,
        AuthKeyId: 111,
        PermAuthKeyId: 222,
        Layer: 222,
        Date: (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        DeviceType: DeviceType.Desktop,
        ClientIp: "127.0.0.1",
        SessionId: 1,
        AccessHashKeyId: 1);

    private static T Unwrap<T>(IObject obj) where T : class =>
        obj is TRpcResult rpc ? rpc.Result.ShouldBeOfType<T>() : obj.ShouldBeOfType<T>();

    private static IChannelReadModel MockChannel(
        long channelId,
        bool broadcast = true,
        string? username = "public_ch",
        bool restrictedSponsored = false,
        bool isDeleted = false,
        bool isMonoforum = false,
        long creatorId = SelfId)
    {
        var mock = new Mock<IChannelReadModel>(MockBehavior.Loose);
        mock.SetupGet(c => c.ChannelId).Returns(channelId);
        mock.SetupGet(c => c.Broadcast).Returns(broadcast);
        mock.SetupGet(c => c.UserName).Returns(username);
        mock.SetupGet(c => c.RestrictedSponsored).Returns(restrictedSponsored);
        mock.SetupGet(c => c.IsDeleted).Returns(isDeleted);
        mock.SetupGet(c => c.IsMonoforum).Returns(isMonoforum);
        mock.SetupGet(c => c.CreatorId).Returns(creatorId);
        return mock.Object;
    }

    private static IUserReadModel MockUser(long userId, bool premium = false, bool bot = false, bool isDeleted = false)
    {
        var mock = new Mock<IUserReadModel>(MockBehavior.Loose);
        mock.SetupGet(u => u.UserId).Returns(userId);
        mock.SetupGet(u => u.Premium).Returns(premium);
        mock.SetupGet(u => u.Bot).Returns(bot);
        mock.SetupGet(u => u.IsDeleted).Returns(isDeleted);
        return mock.Object;
    }

    private static IMessageReadModel MockMessage(IMessageMedia? media, MessageType messageType = MessageType.Document)
    {
        var mock = new Mock<IMessageReadModel>(MockBehavior.Loose);
        mock.SetupGet(m => m.Media2).Returns(media);
        mock.SetupGet(m => m.MessageType).Returns(messageType);
        return mock.Object;
    }

    private static TMessageMediaDocument CreateVideoMedia(bool round = false, bool animated = false, int? ttl = null)
    {
        var attrs = new TVector<IDocumentAttribute>
        {
            new TDocumentAttributeVideo { Duration = 30, W = 1280, H = 720, RoundMessage = round }
        };
        if (animated)
        {
            attrs.Add(new TDocumentAttributeAnimated());
        }

        return new TMessageMediaDocument
        {
            Video = !round && !animated,
            Round = round,
            TtlSeconds = ttl,
            Document = new TDocument
            {
                Id = 9001,
                AccessHash = 123,
                FileReference = new byte[] { 1, 2, 3 },
                Date = 1_700_000_000,
                MimeType = "video/mp4",
                Size = 1024,
                DcId = 2,
                Attributes = attrs
            }
        };
    }

    private static TPhoto CreatePhoto(long id = 5001) => new()
    {
        Id = id,
        AccessHash = 456,
        FileReference = new byte[] { 9, 8, 7 },
        Date = 1_700_000_000,
        DcId = 2,
        Sizes = [new TPhotoSize { Type = "m", W = 320, H = 320, Size = 512 }]
    };

    [Fact]
    public async Task GetSponsoredMessages_Supergroup_ReturnsEmptyForRegular_AndChannelInvalidForVideo()
    {
        var chApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        chApp.Setup(c => c.GetAsync(SupergroupId)).ReturnsAsync(MockChannel(SupergroupId, broadcast: false));
        var userApp = new Mock<IUserAppService>(MockBehavior.Loose);
        userApp.Setup(u => u.GetAsync(SelfId)).ReturnsAsync(MockUser(SelfId));

        var handler = new GetSponsoredMessagesHandler(
            new PeerHelper(),
            Mock.Of<IAccessHashHelper2>(),
            userApp.Object,
            chApp.Object,
            Mock.Of<IQueryProcessor>(),
            Mock.Of<ISponsoredMessagesService>(),
            Mock.Of<IPhotoAppService>(),
            Mock.Of<ILayeredService<IPhotoConverter>>(),
            Mock.Of<IDocumentReader>(),
            Mock.Of<IChatConverterService>(),
            Mock.Of<IUserConverterService>());

        var regular = await handler.HandleAsync(Input(), new RequestGetSponsoredMessages
        {
            Peer = new TInputPeerChannel { ChannelId = SupergroupId, AccessHash = 1 }
        });
        Unwrap<TSponsoredMessagesEmpty>(regular);

        var ex = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(), new RequestGetSponsoredMessages
        {
            Peer = new TInputPeerChannel { ChannelId = SupergroupId, AccessHash = 1 },
            MsgId = 10
        }));
        ex.RpcError.Message.ShouldBe("CHANNEL_INVALID");
    }

    [Fact]
    public async Task GetSponsoredMessages_RegularChannelAd_PopulatesRichFields_AndStripsVideoTimersAndTtlMedia()
    {
        var chApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        chApp.Setup(c => c.GetAsync(BroadcastId)).ReturnsAsync(MockChannel(BroadcastId, broadcast: true));

        var userApp = new Mock<IUserAppService>(MockBehavior.Loose);
        userApp.Setup(u => u.GetAsync(SelfId)).ReturnsAsync(MockUser(SelfId, premium: false));

        var photoRm = Mock.Of<IPhotoReadModel>(p => p.PhotoId == 5001L);
        var photoApp = new Mock<IPhotoAppService>(MockBehavior.Loose);
        photoApp.Setup(p => p.GetListAsync(It.IsAny<IEnumerable<long>>())).ReturnsAsync([photoRm]);

        var photoConverter = new Mock<IPhotoConverter>(MockBehavior.Loose);
        photoConverter.Setup(c => c.ToPhoto(photoRm)).Returns(CreatePhoto(5001));
        var layeredPhoto = new Mock<ILayeredService<IPhotoConverter>>(MockBehavior.Loose);
        layeredPhoto.Setup(l => l.GetConverter(It.IsAny<int>())).Returns(photoConverter.Object);

        var chatConverter = new Mock<IChatConverterService>(MockBehavior.Loose);
        chatConverter.Setup(c => c.GetChannelListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(), null))
            .ReturnsAsync([new TChannel { Id = BroadcastId, Title = "Promo Channel", Photo = new TChatPhotoEmpty() }]);

        var userConverter = new Mock<IUserConverterService>(MockBehavior.Loose);
        userConverter.Setup(u => u.GetUserListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(), true, false))
            .ReturnsAsync([new TUser { Id = OtherUserId, FirstName = "Mentioned" }]);

        var sponsored = new Mock<ISponsoredMessagesService>(MockBehavior.Loose);
        sponsored.Setup(s => s.GetActiveForPeerAsync(It.Is<Peer>(p => p.PeerId == BroadcastId), It.IsAny<int>(), false, SelfId))
            .ReturnsAsync([
                new SponsoredMessageDocument
                {
                    RandomId = [10, 20, 30, 40],
                    PeerType = (int)PeerType.Channel,
                    PeerId = BroadcastId,
                    Recommended = true,
                    CanReport = true,
                    Url = "https://t.me/promo",
                    Title = "Rich Ad",
                    Message = "Click @Mentioned now!",
                    ButtonText = "View Channel",
                    SponsorInfo = "Acme Corp",
                    AdditionalInfo = "Ad ID 42",
                    PostsBetween = 7,
                    // Deliberately set durations on a regular campaign to verify TDLib-invariant stripping
                    MinDisplayDuration = 5,
                    MaxDisplayDuration = 15,
                    StartDelay = 3,
                    BetweenDelay = 9,
                    ColorId = 4,
                    BackgroundEmojiId = 777_888,
                    PhotoId = 5001,
                    MediaPhotoId = 5001,
                    Entities =
                    [
                        new SponsoredMessageEntityDocument { Type = "bold", Offset = 0, Length = 5 },
                        new SponsoredMessageEntityDocument { Type = "mention_name", Offset = 6, Length = 10, UserId = OtherUserId }
                    ],
                    MentionedChannelIds = [BroadcastId]
                }
            ]);

        var handler = new GetSponsoredMessagesHandler(
            new PeerHelper(),
            Mock.Of<IAccessHashHelper2>(),
            userApp.Object,
            chApp.Object,
            Mock.Of<IQueryProcessor>(),
            sponsored.Object,
            photoApp.Object,
            layeredPhoto.Object,
            Mock.Of<IDocumentReader>(),
            chatConverter.Object,
            userConverter.Object);

        var res = await handler.HandleAsync(Input(), new RequestGetSponsoredMessages
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastId, AccessHash = 1 }
        });

        var container = Unwrap<TSponsoredMessages>(res);
        container.PostsBetween.ShouldBe(7);
        container.StartDelay.ShouldBeNull();
        container.BetweenDelay.ShouldBeNull();
        container.Chats.Count.ShouldBe(1);
        container.Users.Count.ShouldBe(1);
        container.Messages.Count.ShouldBe(1);

        var msg = container.Messages[0].ShouldBeOfType<TSponsoredMessage>();
        msg.Recommended.ShouldBeTrue();
        msg.CanReport.ShouldBeTrue();
        msg.Title.ShouldBe("Rich Ad");
        msg.SponsorInfo.ShouldBe("Acme Corp");
        msg.AdditionalInfo.ShouldBe("Ad ID 42");
        msg.MinDisplayDuration.ShouldBeNull();
        msg.MaxDisplayDuration.ShouldBeNull();
        msg.Photo.ShouldBeOfType<TPhoto>().Id.ShouldBe(5001);
        msg.Media.ShouldBeOfType<TMessageMediaPhoto>().Photo.ShouldBeOfType<TPhoto>().Id.ShouldBe(5001);
        var color = msg.Color.ShouldBeOfType<TPeerColor>();
        color.Color.ShouldBe(4);
        color.BackgroundEmojiId.ShouldBe(777_888);
        msg.Entities.ShouldNotBeNull();
        msg.Entities!.Count.ShouldBe(2);
    }

    [Fact]
    public async Task GetSponsoredMessages_VideoAd_ValidatesMessageAndVideo_AndEnforcesTextOnlyAndTimers()
    {
        var chApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        chApp.Setup(c => c.GetAsync(BroadcastId)).ReturnsAsync(MockChannel(BroadcastId, broadcast: true));
        var userApp = new Mock<IUserAppService>(MockBehavior.Loose);
        userApp.Setup(u => u.GetAsync(SelfId)).ReturnsAsync(MockUser(SelfId));

        var queryProcessor = new Mock<IQueryProcessor>(MockBehavior.Loose);
        queryProcessor.Setup(q => q.ProcessAsync(
                It.Is<GetMessageByIdQuery>(x => x.Id == MessageId.Create(BroadcastId, 100).Value),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockMessage(CreateVideoMedia()));
        queryProcessor.Setup(q => q.ProcessAsync(
                It.Is<GetMessageByIdQuery>(x => x.Id == MessageId.Create(BroadcastId, 101).Value),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockMessage(new TMessageMediaPhoto { Photo = CreatePhoto() }, MessageType.Photo));
        queryProcessor.Setup(q => q.ProcessAsync(
                It.Is<GetMessageByIdQuery>(x => x.Id == MessageId.Create(BroadcastId, 404).Value),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((IMessageReadModel?)null);

        var sponsored = new Mock<ISponsoredMessagesService>(MockBehavior.Loose);
        sponsored.Setup(s => s.GetActiveForPeerAsync(It.Is<Peer>(p => p.PeerId == BroadcastId), It.IsAny<int>(), true, SelfId))
            .ReturnsAsync([
                new SponsoredMessageDocument
                {
                    RandomId = [5, 6, 7, 8],
                    PeerType = (int)PeerType.Channel,
                    PeerId = BroadcastId,
                    ForVideo = true,
                    Url = "https://t.me/video_sponsor",
                    Title = "Video Overlay Ad",
                    Message = "Watch more",
                    ButtonText = "Open",
                    PostsBetween = 3,
                    StartDelay = 6,
                    BetweenDelay = 12,
                    MinDisplayDuration = 4,
                    MaxDisplayDuration = 10,
                    MediaPhotoId = 5001 // Must be stripped for video ads!
                }
            ]);

        var handler = new GetSponsoredMessagesHandler(
            new PeerHelper(),
            Mock.Of<IAccessHashHelper2>(),
            userApp.Object,
            chApp.Object,
            queryProcessor.Object,
            sponsored.Object,
            Mock.Of<IPhotoAppService>(),
            Mock.Of<ILayeredService<IPhotoConverter>>(),
            Mock.Of<IDocumentReader>(),
            Mock.Of<IChatConverterService>(),
            Mock.Of<IUserConverterService>());

        // Missing msg_id -> MSG_ID_INVALID
        var missingEx = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(), new RequestGetSponsoredMessages
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastId, AccessHash = 1 },
            MsgId = 404
        }));
        missingEx.RpcError.Message.ShouldBe("MSG_ID_INVALID");

        // Non-video photo post -> TSponsoredMessagesEmpty
        var nonVideo = await handler.HandleAsync(Input(), new RequestGetSponsoredMessages
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastId, AccessHash = 1 },
            MsgId = 101
        });
        Unwrap<TSponsoredMessagesEmpty>(nonVideo);

        // Video post -> text-only video ad with delays & display durations, no posts_between or media
        var videoRes = await handler.HandleAsync(Input(), new RequestGetSponsoredMessages
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastId, AccessHash = 1 },
            MsgId = 100
        });
        var container = Unwrap<TSponsoredMessages>(videoRes);
        container.PostsBetween.ShouldBeNull();
        container.StartDelay.ShouldBe(6);
        container.BetweenDelay.ShouldBe(12);
        container.Messages.Count.ShouldBe(1);
        var ad = container.Messages[0].ShouldBeOfType<TSponsoredMessage>();
        ad.Media.ShouldBeNull();
        ad.MinDisplayDuration.ShouldBe(4);
        ad.MaxDisplayDuration.ShouldBe(10);
    }

    [Fact]
    public async Task GetSponsoredMessages_SecretAdTestChannel_ReturnsSyntheticRegularAndVideoAds()
    {
        var chApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        chApp.Setup(c => c.GetAsync(SecretTestChannelId))
            .ReturnsAsync(MockChannel(SecretTestChannelId, broadcast: true, username: "SecretAdTestChannel"));
        var userApp = new Mock<IUserAppService>(MockBehavior.Loose);
        userApp.Setup(u => u.GetAsync(SelfId)).ReturnsAsync(MockUser(SelfId));

        var queryProcessor = new Mock<IQueryProcessor>(MockBehavior.Loose);
        queryProcessor.Setup(q => q.ProcessAsync(
                It.Is<GetMessageByIdQuery>(x => x.Id == MessageId.Create(SecretTestChannelId, 55).Value),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(MockMessage(CreateVideoMedia()));

        var sponsored = new Mock<ISponsoredMessagesService>(MockBehavior.Loose);
        sponsored.Setup(s => s.GetActiveForPeerAsync(It.IsAny<Peer>(), It.IsAny<int>(), It.IsAny<bool>(), SelfId))
            .ReturnsAsync([]);

        var handler = new GetSponsoredMessagesHandler(
            new PeerHelper(),
            Mock.Of<IAccessHashHelper2>(),
            userApp.Object,
            chApp.Object,
            queryProcessor.Object,
            sponsored.Object,
            Mock.Of<IPhotoAppService>(),
            Mock.Of<ILayeredService<IPhotoConverter>>(),
            Mock.Of<IDocumentReader>(),
            Mock.Of<IChatConverterService>(),
            Mock.Of<IUserConverterService>());

        var regular = Unwrap<TSponsoredMessages>(await handler.HandleAsync(Input(), new RequestGetSponsoredMessages
        {
            Peer = new TInputPeerChannel { ChannelId = SecretTestChannelId, AccessHash = 1 }
        }));
        regular.PostsBetween.ShouldBe(5);
        regular.StartDelay.ShouldBeNull();
        regular.Messages.Count.ShouldBe(1);
        var regMsg = regular.Messages[0].ShouldBeOfType<TSponsoredMessage>();
        SponsoredMessagesService.TryParseSecretAdTestRandomId(regMsg.RandomId.Span, out var parsedId, out var parsedVideo).ShouldBeTrue();
        parsedId.ShouldBe(SecretTestChannelId);
        parsedVideo.ShouldBeFalse();

        var video = Unwrap<TSponsoredMessages>(await handler.HandleAsync(Input(), new RequestGetSponsoredMessages
        {
            Peer = new TInputPeerChannel { ChannelId = SecretTestChannelId, AccessHash = 1 },
            MsgId = 55
        }));
        video.StartDelay.ShouldBe(5);
        video.BetweenDelay.ShouldBe(10);
        video.PostsBetween.ShouldBeNull();
        var vidMsg = video.Messages[0].ShouldBeOfType<TSponsoredMessage>();
        vidMsg.MinDisplayDuration.ShouldBe(5);
        vidMsg.MaxDisplayDuration.ShouldBe(10);
        SponsoredMessagesService.TryParseSecretAdTestRandomId(vidMsg.RandomId.Span, out parsedId, out parsedVideo).ShouldBeTrue();
        parsedVideo.ShouldBeTrue();
    }

    [Fact]
    public async Task GetSponsoredPeers_ValidatesQuery_RespectsPremium_AndDropsUnresolvedPeers()
    {
        var userApp = new Mock<IUserAppService>(MockBehavior.Loose);
        userApp.Setup(u => u.GetAsync(SelfId)).ReturnsAsync(MockUser(SelfId, premium: false));

        var sponsored = new Mock<ISponsoredMessagesService>(MockBehavior.Loose);
        sponsored.Setup(s => s.GetActiveSponsoredPeersAsync("crypto", SelfId, It.IsAny<int>()))
            .ReturnsAsync([
                new SponsoredPeerDocument
                {
                    RandomId = [1, 1, 1, 1],
                    PeerType = (int)PeerType.Channel,
                    PeerId = BroadcastId,
                    Keywords = ["crypto"],
                    SponsorInfo = "Crypto Sponsor",
                    AdditionalInfo = "Verified"
                },
                new SponsoredPeerDocument
                {
                    RandomId = [2, 2, 2, 2],
                    PeerType = (int)PeerType.Channel,
                    PeerId = 999_999_999, // Missing / deleted channel -> must be dropped per TDLib
                    Keywords = ["crypto"]
                }
            ]);

        var chatConverter = new Mock<IChatConverterService>(MockBehavior.Loose);
        chatConverter.Setup(c => c.GetChannelListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(), null))
            .ReturnsAsync([new TChannel { Id = BroadcastId, Title = "Crypto News", Photo = new TChatPhotoEmpty() }]);

        var handler = new GetSponsoredPeersHandler(
            userApp.Object,
            sponsored.Object,
            chatConverter.Object,
            Mock.Of<IUserConverterService>());

        // Empty query -> SEARCH_QUERY_EMPTY
        var emptyEx = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(Input(), new RequestGetSponsoredPeers { Q = "   @ " }));
        emptyEx.RpcError.Message.ShouldBe("SEARCH_QUERY_EMPTY");

        // Short (< 4 chars) -> TSponsoredPeersEmpty
        Unwrap<TSponsoredPeersEmpty>(await handler.HandleAsync(Input(), new RequestGetSponsoredPeers { Q = "abc" }));

        // Valid query -> returns only resolvable peer with Chats populated
        var res = Unwrap<TSponsoredPeers>(await handler.HandleAsync(Input(), new RequestGetSponsoredPeers { Q = "@crypto" }));
        res.Peers.Count.ShouldBe(1);
        res.Peers[0].ShouldBeOfType<TSponsoredPeer>().Peer.ShouldBeOfType<TPeerChannel>().ChannelId.ShouldBe(BroadcastId);
        res.Peers[0].ShouldBeOfType<TSponsoredPeer>().SponsorInfo.ShouldBe("Crypto Sponsor");
        res.Chats.Count.ShouldBe(1);
        res.Users.Count.ShouldBe(0);

        // Premium user with sponsored disabled -> TSponsoredPeersEmpty
        userApp.Setup(u => u.GetAsync(SelfId)).ReturnsAsync(MockUser(SelfId, premium: true));
        sponsored.Setup(s => s.IsSponsoredEnabledForUserAsync(SelfId)).ReturnsAsync(false);
        Unwrap<TSponsoredPeersEmpty>(await handler.HandleAsync(Input(), new RequestGetSponsoredPeers { Q = "crypto" }));
    }

    [Fact]
    public async Task ReportSponsoredMessage_EnforcesAdExpired_MultiStepOptions_PremiumHideAds_AndOptionInvalid()
    {
        var sponsored = new Mock<ISponsoredMessagesService>(MockBehavior.Loose);
        var userApp = new Mock<IUserAppService>(MockBehavior.Loose);
        var handler = new ReportSponsoredMessageHandler(sponsored.Object, userApp.Object,
            new MyTelegram.Messenger.Tests.Feed.EmptyFeedSponsoredStore());

        // Unknown / expired ad -> 400 AD_EXPIRED
        sponsored.Setup(s => s.ResolveActiveAdAsync(It.Is<byte[]>(b => b[0] == 99), It.IsAny<int>()))
            .ReturnsAsync((SponsoredAdResolution?)null);
        var expiredEx = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(), new RequestReportSponsoredMessage
        {
            RandomId = new byte[] { 99, 1 },
            Option = ReadOnlyMemory<byte>.Empty
        }));
        expiredEx.RpcError.Message.ShouldBe("AD_EXPIRED");

        // CanReport == false -> 400 AD_EXPIRED
        sponsored.Setup(s => s.ResolveActiveAdAsync(It.Is<byte[]>(b => b[0] == 98), It.IsAny<int>()))
            .ReturnsAsync(new SponsoredAdResolution(SponsoredAdKind.Message, CanReport: false, IsActive: true));
        var nonReportableEx = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(), new RequestReportSponsoredMessage
        {
            RandomId = new byte[] { 98, 1 },
            Option = ReadOnlyMemory<byte>.Empty
        }));
        nonReportableEx.RpcError.Message.ShouldBe("AD_EXPIRED");

        // Valid reportable ad
        var validId = new byte[] { 7, 7, 7, 7 };
        sponsored.Setup(s => s.ResolveActiveAdAsync(It.Is<byte[]>(b => Enumerable.SequenceEqual(b, validId)), It.IsAny<int>()))
            .ReturnsAsync(new SponsoredAdResolution(SponsoredAdKind.Peer, CanReport: true, IsActive: true));

        // Step 1 -> root menu including "1", "cat:spam", "hide_ads"
        var step1 = Unwrap<TSponsoredMessageReportResultChooseOption>(await handler.HandleAsync(Input(), new RequestReportSponsoredMessage
        {
            RandomId = validId,
            Option = ReadOnlyMemory<byte>.Empty
        }));
        step1.Options.Select(o => Encoding.UTF8.GetString(o.Option.Span)).ShouldContain("cat:spam");
        step1.Options.Select(o => Encoding.UTF8.GetString(o.Option.Span)).ShouldContain("hide_ads");

        // Step 2 -> nested sub-options
        var step2 = Unwrap<TSponsoredMessageReportResultChooseOption>(await handler.HandleAsync(Input(), new RequestReportSponsoredMessage
        {
            RandomId = validId,
            Option = Encoding.UTF8.GetBytes("cat:spam")
        }));
        step2.Options.Select(o => Encoding.UTF8.GetString(o.Option.Span)).ShouldContain("spam:irrelevant");

        // hide_ads as non-Premium -> 400 PREMIUM_ACCOUNT_REQUIRED
        userApp.Setup(u => u.GetAsync(SelfId)).ReturnsAsync(MockUser(SelfId, premium: false));
        var premEx = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(), new RequestReportSponsoredMessage
        {
            RandomId = validId,
            Option = Encoding.UTF8.GetBytes("hide_ads")
        }));
        premEx.RpcError.ErrorCode.ShouldBe(400);
        premEx.RpcError.Message.ShouldBe("PREMIUM_ACCOUNT_REQUIRED");

        // hide_ads as Premium -> AdsHidden + disables sponsored messages
        userApp.Setup(u => u.GetAsync(SelfId)).ReturnsAsync(MockUser(SelfId, premium: true));
        Unwrap<TSponsoredMessageReportResultAdsHidden>(await handler.HandleAsync(Input(), new RequestReportSponsoredMessage
        {
            RandomId = validId,
            Option = Encoding.UTF8.GetBytes("hide_ads")
        }));
        sponsored.Verify(s => s.SetSponsoredEnabledForUserAsync(SelfId, false), Times.Once);

        // Invalid option -> 400 OPTION_INVALID
        var invalidOptEx = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(), new RequestReportSponsoredMessage
        {
            RandomId = validId,
            Option = Encoding.UTF8.GetBytes("bogus_option")
        }));
        invalidOptEx.RpcError.Message.ShouldBe("OPTION_INVALID");

        // Final leaf option -> Reported
        Unwrap<TSponsoredMessageReportResultReported>(await handler.HandleAsync(Input(), new RequestReportSponsoredMessage
        {
            RandomId = validId,
            Option = Encoding.UTF8.GetBytes("spam:irrelevant")
        }));
        sponsored.Verify(s => s.RecordReportAsync(SelfId, It.IsAny<byte[]>(), SponsoredAdKind.Peer, "spam:irrelevant", true, It.IsAny<int>()), Times.Once);
    }

    [Fact]
    public async Task ViewAndClickSponsoredMessage_ReturnFalseForUnknown_AndTrueForActive()
    {
        var validId = new byte[] { 11, 22, 33, 44 };
        var unknownId = new byte[] { 55, 66, 77, 88 };

        var sponsored = new Mock<ISponsoredMessagesService>(MockBehavior.Loose);
        sponsored.Setup(s => s.ResolveActiveAdAsync(It.Is<byte[]>(b => Enumerable.SequenceEqual(b, validId)), It.IsAny<int>()))
            .ReturnsAsync(new SponsoredAdResolution(SponsoredAdKind.Message, CanReport: true, IsActive: true));
        sponsored.Setup(s => s.ResolveActiveAdAsync(It.Is<byte[]>(b => Enumerable.SequenceEqual(b, unknownId)), It.IsAny<int>()))
            .ReturnsAsync((SponsoredAdResolution?)null);

        var viewHandler = new ViewSponsoredMessageHandler(sponsored.Object);
        var clickHandler = new ClickSponsoredMessageHandler(sponsored.Object);

        Unwrap<TBoolFalse>(await viewHandler.HandleAsync(Input(), new RequestViewSponsoredMessage { RandomId = unknownId }));
        Unwrap<TBoolFalse>(await clickHandler.HandleAsync(Input(), new RequestClickSponsoredMessage { RandomId = unknownId }));

        Unwrap<TBoolTrue>(await viewHandler.HandleAsync(Input(), new RequestViewSponsoredMessage { RandomId = validId }));
        Unwrap<TBoolTrue>(await clickHandler.HandleAsync(Input(), new RequestClickSponsoredMessage
        {
            RandomId = validId,
            Media = true,
            Fullscreen = true
        }));

        sponsored.Verify(s => s.RecordViewAsync(SelfId, It.IsAny<byte[]>(), SponsoredAdKind.Message, It.IsAny<int>()), Times.Once);
        sponsored.Verify(s => s.RecordClickAsync(SelfId, It.IsAny<byte[]>(), SponsoredAdKind.Message, true, true, It.IsAny<int>()), Times.Once);
    }

    [Fact]
    public async Task RestrictSponsoredMessages_ThrowsChatNotModified_AndRejectsDeletedChannel()
    {
        var chApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        chApp.Setup(c => c.GetAsync((long?)BroadcastId))
            .ReturnsAsync(MockChannel(BroadcastId, broadcast: true, restrictedSponsored: true));
        chApp.Setup(c => c.GetAsync((long?)SupergroupId))
            .ReturnsAsync(MockChannel(SupergroupId, broadcast: true, isDeleted: true));

        var handler = new RestrictSponsoredMessagesHandler(
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>(),
            chApp.Object,
            Mock.Of<IChannelAdminRightsChecker>(),
            Mock.Of<IBoostLevelCalculator>(),
            new AppConfigHelper(),
            Mock.Of<ICommandBus>(),
            Mock.Of<IEventBus>());

        var notModEx = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(), new RequestRestrictSponsoredMessages
        {
            Channel = new TInputChannel { ChannelId = BroadcastId, AccessHash = 1 },
            Restricted = true
        }));
        notModEx.RpcError.Message.ShouldBe("CHAT_NOT_MODIFIED");

        var deletedEx = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(), new RequestRestrictSponsoredMessages
        {
            Channel = new TInputChannel { ChannelId = SupergroupId, AccessHash = 1 },
            Restricted = true
        }));
        deletedEx.RpcError.Message.ShouldBe("CHANNEL_INVALID");
    }

    [Fact]
    public void CommandServerRouting_IncludesRestrictSponsoredMessages_AndSideBugBoostChannelHandlers()
    {
        ObjectIdConsts.CommandServerHandlers.ContainsKey(0x9ae91519u).ShouldBeTrue();
        ObjectIdConsts.CommandServerHandlers.ContainsKey(0xad399ceeu).ShouldBeTrue();
        ObjectIdConsts.CommandServerHandlers.ContainsKey(0x3cd930b7u).ShouldBeTrue();

        var method = typeof(MessengerEventHandler).GetMethod(
            "ShouldForwardToCommandServer",
            BindingFlags.Static | BindingFlags.NonPublic);
        method.ShouldNotBeNull();
        ((bool)method!.Invoke(null, [0x9ae91519u])!).ShouldBeTrue();
        ((bool)method.Invoke(null, [0xad399ceeu])!).ShouldBeTrue();
        ((bool)method.Invoke(null, [0x3cd930b7u])!).ShouldBeTrue();
    }

    [Fact]
    public async Task DeleteChannelHandler_ReleasesUsernames_InvalidatesCache_AndCleansUpDialogsAndMembers()
    {
        var chApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        chApp.Setup(c => c.GetAsync((long?)BroadcastId))
            .ReturnsAsync(MockChannel(BroadcastId, broadcast: true, username: "SecretAdTestChannel"));
        var commandBus = new Mock<ICommandBus>(MockBehavior.Loose);
        var cleanup = new Mock<IChannelDeletionCleanupService>(MockBehavior.Loose);

        var handler = new DeleteChannelHandler(
            commandBus.Object,
            Mock.Of<IChannelAdminRightsChecker>(),
            new PeerHelper(),
            chApp.Object,
            cleanup.Object,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeleteChannelHandler>.Instance);

        await handler.HandleAsync(Input(), new RequestDeleteChannel
        {
            Channel = new TInputChannel { ChannelId = BroadcastId, AccessHash = 1 }
        });

        commandBus.Verify(b => b.PublishAsync(
            It.Is<DeleteChannelCommand>(c => c.AggregateId == ChannelId.Create(BroadcastId)),
            It.IsAny<CancellationToken>()), Times.Once);
        commandBus.Verify(b => b.PublishAsync(
            It.Is<DeleteUserNameCommand>(c => c.AggregateId == UserNameId.Create("secretadtestchannel")),
            It.IsAny<CancellationToken>()), Times.Once);
        chApp.Verify(c => c.InvalidateCache(BroadcastId), Times.Once);
        cleanup.Verify(c => c.CleanupDeletedChannelAsync(BroadcastId, It.IsAny<CancellationToken>()), Times.Once);

        // Already-deleted channel must throw CHANNEL_INVALID
        chApp.Setup(c => c.GetAsync((long?)SupergroupId))
            .ReturnsAsync(MockChannel(SupergroupId, broadcast: true, isDeleted: true));
        var ex = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(), new RequestDeleteChannel
        {
            Channel = new TInputChannel { ChannelId = SupergroupId, AccessHash = 1 }
        }));
        ex.RpcError.Message.ShouldBe("CHANNEL_INVALID");
    }

    [RequiresMongoDbFact]
    public async Task ChannelDeletionCleanupService_MarksChannelDialogsDeleted_AndMembersLeft()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var dialogs = mongo.Database.GetCollection<BsonDocument>(ChannelDeletionCleanupService.DialogCollectionName);
        var members = mongo.Database.GetCollection<BsonDocument>(ChannelDeletionCleanupService.ChannelMemberCollectionName);

        await dialogs.InsertManyAsync([
            new BsonDocument { ["_id"] = "d1", ["OwnerId"] = SelfId, ["ToPeerType"] = (int)PeerType.Channel, ["ToPeerId"] = BroadcastId, ["IsDeleted"] = false },
            new BsonDocument { ["_id"] = "d2", ["OwnerId"] = OtherUserId, ["ToPeerType"] = (int)PeerType.Channel, ["ToPeerId"] = BroadcastId, ["IsDeleted"] = false },
            new BsonDocument { ["_id"] = "d3", ["OwnerId"] = SelfId, ["ToPeerType"] = (int)PeerType.Channel, ["ToPeerId"] = SupergroupId, ["IsDeleted"] = false },
            new BsonDocument { ["_id"] = "d4", ["OwnerId"] = SelfId, ["ToPeerType"] = (int)PeerType.User, ["ToPeerId"] = BroadcastId, ["IsDeleted"] = false }
        ]);
        await members.InsertManyAsync([
            new BsonDocument { ["_id"] = "m1", ["ChannelId"] = BroadcastId, ["UserId"] = SelfId, ["Left"] = false },
            new BsonDocument { ["_id"] = "m2", ["ChannelId"] = BroadcastId, ["UserId"] = OtherUserId, ["Left"] = false },
            new BsonDocument { ["_id"] = "m3", ["ChannelId"] = SupergroupId, ["UserId"] = SelfId, ["Left"] = false }
        ]);

        var service = new ChannelDeletionCleanupService(mongo.Database);
        await service.CleanupDeletedChannelAsync(BroadcastId);

        (await dialogs.Find(new BsonDocument("_id", "d1")).FirstAsync())["IsDeleted"].AsBoolean.ShouldBeTrue();
        (await dialogs.Find(new BsonDocument("_id", "d2")).FirstAsync())["IsDeleted"].AsBoolean.ShouldBeTrue();
        (await dialogs.Find(new BsonDocument("_id", "d3")).FirstAsync())["IsDeleted"].AsBoolean.ShouldBeFalse();
        (await dialogs.Find(new BsonDocument("_id", "d4")).FirstAsync())["IsDeleted"].AsBoolean.ShouldBeFalse();

        (await members.Find(new BsonDocument("_id", "m1")).FirstAsync())["Left"].AsBoolean.ShouldBeTrue();
        (await members.Find(new BsonDocument("_id", "m2")).FirstAsync())["Left"].AsBoolean.ShouldBeTrue();
        (await members.Find(new BsonDocument("_id", "m3")).FirstAsync())["Left"].AsBoolean.ShouldBeFalse();
    }

    [Fact]
    public async Task DeletedChannel_GetPeerDialogs_AndGetChannels_ReturnChannelForbidden_WithoutGhostDialogs()
    {
        var deletedChannel = MockChannel(BroadcastId, broadcast: true, isDeleted: true);
        var forbidden = new TChannelForbidden
        {
            Id = BroadcastId,
            Broadcast = true,
            AccessHash = 99,
            Title = "Deleted Test"
        };

        var chApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        chApp.Setup(c => c.GetAsync((long?)BroadcastId)).ReturnsAsync(deletedChannel);
        var chatConv = new Mock<IChatConverterService>(MockBehavior.Loose);
        chatConv.Setup(c => c.ToChannel(It.IsAny<IRequestWithAccessHashKeyId>(), deletedChannel, null, null, null))
            .Returns(forbidden);
        chatConv.Setup(c => c.GetChannelListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(),
                It.IsAny<IReadOnlyCollection<IChannelMemberReadModel>?>()))
            .ReturnsAsync([]);

        var ptsHelper = new Mock<IPtsHelper>(MockBehavior.Loose);
        ptsHelper.Setup(p => p.GetPtsForUserAsync(SelfId)).ReturnsAsync(new MyTelegram.Messenger.Services.Caching.PtsCacheItem(SelfId, 10, 0, 12345));

        var dialogApp = new Mock<IDialogAppService>(MockBehavior.Strict);
        var peerDialogsHandler = new GetPeerDialogsHandler(
            dialogApp.Object,
            new PeerHelper(),
            ptsHelper.Object,
            Mock.Of<IQueryProcessor>(),
            Mock.Of<IUserConverterService>(),
            Mock.Of<IDialogConverterService>(),
            chApp.Object,
            chatConv.Object);

        var peerDialogs = Unwrap<TPeerDialogs>(await peerDialogsHandler.HandleAsync(Input(), new RequestGetPeerDialogs
        {
            Peers = [new TInputDialogPeer { Peer = new TInputPeerChannel { ChannelId = BroadcastId, AccessHash = 1 } }]
        }));
        peerDialogs.Dialogs.Count.ShouldBe(0);
        peerDialogs.Chats.Count.ShouldBe(1);
        peerDialogs.Chats[0].ShouldBeOfType<TChannelForbidden>().Id.ShouldBe(BroadcastId);

        var getChannelsHandler = new GetChannelsHandler(
            chatConv.Object,
            chApp.Object,
            Mock.Of<IQueryProcessor>(),
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>());
        var chats = Unwrap<TChats>(await getChannelsHandler.HandleAsync(Input(), new RequestGetChannels
        {
            Id = [new TInputChannel { ChannelId = BroadcastId, AccessHash = 1 }]
        }));
        chats.Chats.Count.ShouldBe(1);
        chats.Chats[0].ShouldBeOfType<TChannelForbidden>().Id.ShouldBe(BroadcastId);
    }

    [Fact]
    public async Task DeletedChannel_GetHistory_ThrowsChannelPrivate()
    {
        var deletedChannel = MockChannel(BroadcastId, broadcast: true, isDeleted: true);
        var chApp = new Mock<IChannelAppService>(MockBehavior.Loose);
        chApp.Setup(c => c.GetAsync((long?)BroadcastId)).ReturnsAsync(deletedChannel);

        var handler = new GetHistoryHandler(
            Mock.Of<IMessageAppService>(),
            Mock.Of<IQueryProcessor>(),
            new PeerHelper(),
            chApp.Object,
            Mock.Of<IGetHistoryConverterService>(),
            Mock.Of<IAccessHashHelper2>());

        var ex = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(Input(), new RequestGetHistory
        {
            Peer = new TInputPeerChannel { ChannelId = BroadcastId, AccessHash = 1 },
            Limit = 20
        }));
        ex.RpcError.Message.ShouldBe("CHANNEL_PRIVATE");
    }

    [RequiresMongoDbFact]
    public async Task SponsoredMessagesService_MongoLifecycle_TargetingViewsClicksReportsAndPeers()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var service = new SponsoredMessagesService(mongo.Database);
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var campaigns = mongo.Database.GetCollection<SponsoredMessageDocument>(SponsoredMessagesService.CampaignsCollection);
        var peersCol = mongo.Database.GetCollection<SponsoredPeerDocument>(SponsoredMessagesService.SponsoredPeersCollection);

        var targetedId = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var wildcardId = new byte[] { 2, 2, 3, 4, 5, 6, 7, 8 };
        var videoId = new byte[] { 3, 2, 3, 4, 5, 6, 7, 8 };
        var expiredId = new byte[] { 4, 2, 3, 4, 5, 6, 7, 8 };
        var peerAdId = new byte[] { 5, 2, 3, 4, 5, 6, 7, 8 };

        await campaigns.InsertManyAsync([
            new SponsoredMessageDocument
            {
                RandomId = targetedId,
                PeerType = (int)PeerType.Channel,
                PeerId = BroadcastId,
                Priority = 1,
                Title = "Targeted",
                Url = "https://t.me/targeted",
                Message = "Targeted ad",
                Active = true
            },
            new SponsoredMessageDocument
            {
                RandomId = wildcardId,
                PeerType = (int)PeerType.Channel,
                PeerId = 0,
                Priority = 100,
                Title = "Wildcard",
                Url = "https://t.me/wildcard",
                Message = "Global ad",
                Active = true
            },
            new SponsoredMessageDocument
            {
                RandomId = videoId,
                PeerType = (int)PeerType.Channel,
                PeerId = BroadcastId,
                ForVideo = true,
                Title = "Video Ad",
                Url = "https://t.me/vid",
                Message = "Video ad",
                MinDisplayDuration = 5,
                MaxDisplayDuration = 12,
                Active = true
            },
            new SponsoredMessageDocument
            {
                RandomId = expiredId,
                PeerType = (int)PeerType.Channel,
                PeerId = BroadcastId,
                Title = "Expired",
                Url = "https://t.me/old",
                Message = "Old",
                ExpireDate = now - 60,
                Active = true
            }
        ]);

        await peersCol.InsertOneAsync(new SponsoredPeerDocument
        {
            RandomId = peerAdId,
            PeerType = (int)PeerType.Channel,
            PeerId = BroadcastId,
            Keywords = ["testgram", "news"],
            SponsorInfo = "News Network",
            Active = true
        });

        // Regular channel query returns targeted first, then wildcard; excludes video & expired
        var regular = await service.GetActiveForPeerAsync(new Peer(PeerType.Channel, BroadcastId), now, forVideo: false, userId: SelfId);
        regular.Count.ShouldBe(2);
        regular[0].Title.ShouldBe("Targeted");
        regular[1].Title.ShouldBe("Wildcard");

        // Video query returns only ForVideo campaign
        var video = await service.GetActiveForPeerAsync(new Peer(PeerType.Channel, BroadcastId), now, forVideo: true, userId: SelfId);
        video.Count.ShouldBe(1);
        video[0].Title.ShouldBe("Video Ad");

        // ResolveActiveAdAsync checks messages, peers, expired, and SecretAdTestChannel
        (await service.ResolveActiveAdAsync(targetedId, now))!.IsActive.ShouldBeTrue();
        (await service.ResolveActiveAdAsync(expiredId, now))!.IsActive.ShouldBeFalse();
        (await service.ResolveActiveAdAsync(peerAdId, now))!.Kind.ShouldBe(SponsoredAdKind.Peer);
        var secretId = SponsoredMessagesService.CreateSecretAdTestRandomId(SecretTestChannelId, forVideo: false);
        (await service.ResolveActiveAdAsync(secretId, now))!.Kind.ShouldBe(SponsoredAdKind.SecretTestChannel);

        // View deduplication: second view from same user does NOT double-increment ViewsCount
        (await service.RecordViewAsync(SelfId, targetedId, SponsoredAdKind.Message, now)).ShouldBeTrue();
        (await service.RecordViewAsync(SelfId, targetedId, SponsoredAdKind.Message, now)).ShouldBeFalse();
        (await service.RecordViewAsync(OtherUserId, targetedId, SponsoredAdKind.Message, now)).ShouldBeTrue();

        await service.RecordClickAsync(SelfId, targetedId, SponsoredAdKind.Message, media: true, fullscreen: false, now);
        await service.RecordReportAsync(SelfId, targetedId, SponsoredAdKind.Message, "spam:irrelevant", hideForUser: true, now);

        var updatedCampaign = await campaigns.Find(c => c.RandomId == targetedId).FirstAsync();
        updatedCampaign.ViewsCount.ShouldBe(2);
        updatedCampaign.ClicksCount.ShouldBe(1);
        updatedCampaign.ReportsCount.ShouldBe(1);

        // Targeted ad is now hidden for SelfId, but still visible for OtherUserId
        var afterReportSelf = await service.GetActiveForPeerAsync(new Peer(PeerType.Channel, BroadcastId), now, forVideo: false, userId: SelfId);
        afterReportSelf.Count.ShouldBe(1);
        afterReportSelf[0].Title.ShouldBe("Wildcard");

        var afterReportOther = await service.GetActiveForPeerAsync(new Peer(PeerType.Channel, BroadcastId), now, forVideo: false, userId: OtherUserId);
        afterReportOther.Count.ShouldBe(2);

        // Sponsored peers search & hide
        var foundPeers = await service.GetActiveSponsoredPeersAsync("testgram", SelfId, now);
        foundPeers.Count.ShouldBe(1);
        await service.RecordReportAsync(SelfId, peerAdId, SponsoredAdKind.Peer, "1", hideForUser: true, now);
        (await service.GetActiveSponsoredPeersAsync("testgram", SelfId, now)).Count.ShouldBe(0);
    }
}
