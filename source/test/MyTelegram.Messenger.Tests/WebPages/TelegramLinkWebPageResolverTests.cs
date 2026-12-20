using System.Net;
using System.Net.Http;
using System.Text;
using EventFlow;
using EventFlow.Aggregates.ExecutionResults;
using EventFlow.Commands;
using EventFlow.Queries;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Converters.TLObjects.Interfaces;
using MyTelegram.Domain;
using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.Domain.Shared;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Chatlists;
using MyTelegram.Messenger.Handlers.LatestLayer.Help;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Handlers.LatestLayer.Stories;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Business;
using MyTelegram.Messenger.Services.Entities;
using MyTelegram.Messenger.Services.Folders;
using MyTelegram.Messenger.Services.GeoLive;
using MyTelegram.Messenger.Services.Giveaways;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.PaidMedia;
using MyTelegram.Messenger.Services.Phone;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.Scheduled;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.Stickers;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Messenger.Services.Themes;
using MyTelegram.Messenger.Services.WallPapers;
using MyTelegram.Messenger.Services.WebPages;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Extensions;
using MyTelegram.Schema.Messages;
using MyTelegram.Services.Services;
using MyTelegram.Services.TLObjectConverters;

namespace MyTelegram.Messenger.Tests.WebPages;

public sealed class TelegramLinkWebPageResolverTests
{
    private const long CallerUserId = 1001;
    private const string CustomDomain = "https://links.testgram.example";
    private static readonly IPAddress PublicIp = IPAddress.Parse("93.184.216.34");

    private static IOptionsMonitor<T> MonitorOf<T>(T value)
    {
        var mock = new Mock<IOptionsMonitor<T>>();
        mock.Setup(x => x.CurrentValue).Returns(value);
        return mock.Object;
    }

    private static T Unwrap<T>(IObject? result) => (T)(result is TRpcResult rpc ? rpc.Result : result!);

    private static IRequestInput CreateRequestInput(long userId = CallerUserId)
    {
        var mock = new Mock<IRequestInput>(MockBehavior.Loose);
        mock.SetupGet(x => x.UserId).Returns(userId);
        mock.SetupGet(x => x.AuthKeyId).Returns(2001);
        mock.SetupGet(x => x.PermAuthKeyId).Returns(2001);
        mock.SetupGet(x => x.AccessHashKeyId).Returns(2001);
        mock.SetupGet(x => x.Layer).Returns(237);
        mock.SetupGet(x => x.RequestId).Returns(Guid.NewGuid());
        return mock.Object;
    }

    private static TPhoto MakePhoto(long id) => new()
    {
        Id = id,
        AccessHash = id + 100,
        FileReference = new byte[] { 1, 2, 3, 4 },
        Date = 1_700_000_000,
        DcId = 2,
        Sizes = [new TPhotoSize { Type = "m", W = 160, H = 160, Size = 1024 }]
    };

    private static TDocument MakeStickerDoc(long id, bool isEmoji = false) => new()
    {
        Id = id,
        AccessHash = id + 200,
        FileReference = new byte[] { 5, 6, 7, 8 },
        Date = 1_700_000_000,
        MimeType = "application/x-tgsticker",
        Size = 2048,
        DcId = 2,
        Thumbs = [],
        Attributes =
        [
            isEmoji
                ? new TDocumentAttributeCustomEmoji { Alt = "😀", Stickerset = new TInputStickerSetEmpty() }
                : new TDocumentAttributeSticker { Alt = "🔥", Stickerset = new TInputStickerSetEmpty() }
        ]
    };

    private static TDocument MakeVideoDoc(long id, bool round = false) => new()
    {
        Id = id,
        AccessHash = id + 300,
        FileReference = new byte[] { 9, 10, 11, 12 },
        Date = 1_700_000_000,
        MimeType = "video/mp4",
        Size = 4096,
        DcId = 2,
        Thumbs = [],
        Attributes =
        [
            new TDocumentAttributeVideo { Duration = 5, W = 640, H = 360, RoundMessage = round }
        ]
    };

    private static Schema.TWebPage RoundTripWebPage(Schema.TWebPage page)
    {
        var bytes = page.ToBytes()!;
        var memory = new ReadOnlyMemory<byte>(bytes);
        return memory.Read<MyTelegram.Schema.IWebPage>().ShouldBeOfType<Schema.TWebPage>();
    }

    private sealed class ResolverHarness
    {
        private readonly Dictionary<string, IUserNameReadModel> _usernames = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, IChatInviteReadModel> _invites = new(StringComparer.Ordinal);
        private readonly Dictionary<string, IUserReadModel> _phones = new(StringComparer.Ordinal);
        private readonly Dictionary<(long OwnerPeerId, int MessageId), IMessageReadModel> _messages = new();
        private readonly Dictionary<(long OwnerPeerId, long GroupedId), IReadOnlyCollection<IMessageReadModel>> _albums = new();
        private readonly Dictionary<long, IChannelReadModel> _channels = new();
        private readonly Dictionary<long, IUserReadModel> _users = new();
        private readonly Dictionary<long, IPhotoReadModel> _photos = new();

        public Mock<IQueryProcessor> QueryProcessor { get; } = new();
        public Mock<IUserAppService> UserAppService { get; } = new();
        public Mock<IChannelAppService> ChannelAppService { get; } = new();
        public Mock<IPhotoAppService> PhotoAppService { get; } = new();
        public Mock<IPhotoConverter> PhotoConverter { get; } = new();
        public Mock<IPrivacyAppService> PrivacyAppService { get; } = new();
        public Mock<IMessageEncryptionHelper> EncryptionHelper { get; } = new();
        public Mock<IFileReferenceHelper> FileRefHelper { get; } = new();
        public Mock<IStickerSetStore> StickerSetStore { get; } = new();
        public Mock<IStickerSetMapper> StickerSetMapper { get; } = new();
        public Mock<IStoryAccessService> StoryAccessService { get; } = new();
        public Mock<IStoryResponseBuilder> StoryResponseBuilder { get; } = new();
        public Mock<IStoryAlbumService> StoryAlbumService { get; } = new();
        public Mock<ICloudThemeService> CloudThemeService { get; } = new();
        public Mock<IWallPaperCatalog> WallPaperCatalog { get; } = new();
        public Mock<IChatlistInviteStore> ChatlistInviteStore { get; } = new();
        public Mock<IBotAppStore> BotAppStore { get; } = new();
        public Mock<IBusinessChatLinkStore> BusinessChatLinkStore { get; } = new();
        public Mock<IStarGiftCollectionService> StarGiftCollectionService { get; } = new();

        public ResolverHarness()
        {
            FileRefHelper.Setup(x => x.Create(It.IsAny<AccessHashType>(), It.IsAny<long>()))
                .Returns(new byte[] { 1, 2, 3, 4 });
            PhotoConverter.Setup(x => x.ToPhoto(It.IsAny<IPhotoReadModel?>()))
                .Returns<IPhotoReadModel?>(p => p == null ? new TPhotoEmpty() : MakePhoto(p.PhotoId));
            StoryResponseBuilder.Setup(x => x.GetStoryPhotosAsync(It.IsAny<IEnumerable<StoryDocument>>()))
                .ReturnsAsync(new Dictionary<long, IPhotoReadModel>());
            StoryResponseBuilder.Setup(x => x.GetStoryDocumentsAsync(It.IsAny<IEnumerable<StoryDocument>>()))
                .ReturnsAsync(new Dictionary<long, IDocumentReadModel>());
            StoryAccessService.Setup(x => x.GetViewerContextAsync(It.IsAny<long>(), It.IsAny<IEnumerable<long>?>()))
                .ReturnsAsync((long uid, IEnumerable<long>? _) => new StoryViewerContext { UserId = uid });

            QueryProcessor.Setup(x => x.ProcessAsync(It.IsAny<IQuery<IUserNameReadModel?>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IQuery<IUserNameReadModel?> q, CancellationToken _) =>
                    q is GetUserNameByNameQuery u && _usernames.TryGetValue(u.Name, out var m) ? m : null);

            QueryProcessor.Setup(x => x.ProcessAsync(It.IsAny<IQuery<IChatInviteReadModel?>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IQuery<IChatInviteReadModel?> q, CancellationToken _) =>
                    q is GetChatInviteByLinkQuery i && _invites.TryGetValue(i.Link, out var m) ? m : null);

            QueryProcessor.Setup(x => x.ProcessAsync(It.IsAny<IQuery<IUserReadModel?>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IQuery<IUserReadModel?> q, CancellationToken _) =>
                    q is GetUserByPhoneNumberQuery p && _phones.TryGetValue(p.PhoneNumber, out var m) ? m : null);

            QueryProcessor.Setup(x => x.ProcessAsync(It.IsAny<IQuery<IMessageReadModel?>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IQuery<IMessageReadModel?> q, CancellationToken _) =>
                    q is GetMessageByPeerIdAndMessageIdQuery gm && _messages.TryGetValue((gm.OwnerPeerId, gm.MessageId), out var m) ? m : null);

            QueryProcessor.Setup(x => x.ProcessAsync(It.IsAny<IQuery<IReadOnlyCollection<IMessageReadModel>>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IQuery<IReadOnlyCollection<IMessageReadModel>> q, CancellationToken _) =>
                    q is GetMessagesByGroupedIdQuery ga && _albums.TryGetValue((ga.OwnerPeerId, ga.GroupedId), out var list)
                        ? list
                        : Array.Empty<IMessageReadModel>());

            ChannelAppService.Setup(x => x.GetAsync(It.IsAny<long?>()))
                .ReturnsAsync((long? id) => id.HasValue && _channels.TryGetValue(id.Value, out var c) ? c : null);
            ChannelAppService.Setup(x => x.GetAsync(It.IsAny<long>()))
                .ReturnsAsync((long id) => _channels[id]);

            UserAppService.Setup(x => x.GetAsync(It.IsAny<long?>()))
                .ReturnsAsync((long? id) => id.HasValue && _users.TryGetValue(id.Value, out var u) ? u : null);
            UserAppService.Setup(x => x.GetAsync(It.IsAny<long>()))
                .ReturnsAsync((long id) => _users[id]);

            PhotoAppService.Setup(x => x.GetAsync(It.IsAny<long?>()))
                .ReturnsAsync((long? id) => id.HasValue && _photos.TryGetValue(id.Value, out var p) ? p : null);
            PhotoAppService.Setup(x => x.GetAsync(It.IsAny<long>()))
                .ReturnsAsync((long id) => _photos[id]);
        }

        public TelegramLinkWebPageResolver Build(
            IMongoDatabase mongoDatabase,
            string joinChatDomain = CustomDomain,
            string siteName = "Testgram")
        {
            var layeredPhoto = new Mock<ILayeredService<IPhotoConverter>>();
            layeredPhoto.Setup(x => x.GetConverter(It.IsAny<int>())).Returns(PhotoConverter.Object);

            return new TelegramLinkWebPageResolver(
                MonitorOf(new MyTelegramMessengerServerOptions { JoinChatDomain = joinChatDomain }),
                MonitorOf(new WebPageOptions { Enabled = true, SiteName = siteName }),
                mongoDatabase,
                QueryProcessor.Object,
                UserAppService.Object,
                ChannelAppService.Object,
                PhotoAppService.Object,
                layeredPhoto.Object,
                PrivacyAppService.Object,
                EncryptionHelper.Object,
                FileRefHelper.Object,
                StickerSetStore.Object,
                StickerSetMapper.Object,
                StoryAccessService.Object,
                StoryResponseBuilder.Object,
                StoryAlbumService.Object,
                CloudThemeService.Object,
                WallPaperCatalog.Object,
                ChatlistInviteStore.Object,
                BotAppStore.Object,
                BusinessChatLinkStore.Object,
                StarGiftCollectionService.Object,
                new ThrowingLogger<TelegramLinkWebPageResolver>());
        }

        private sealed class ThrowingLogger<T> : ILogger<T>
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (exception != null)
                {
                    throw new InvalidOperationException($"Logged exception: {formatter(state, exception)}", exception);
                }
            }
        }

        public void SetupPhoto(long photoId)
        {
            var model = new Mock<IPhotoReadModel>();
            model.SetupGet(x => x.PhotoId).Returns(photoId);
            _photos[photoId] = model.Object;
        }

        public void SetupUsername(string username, PeerType peerType, long peerId)
        {
            var model = new Mock<IUserNameReadModel>();
            model.SetupGet(x => x.UserName).Returns(username.ToLowerInvariant());
            model.SetupGet(x => x.PeerType).Returns(peerType);
            model.SetupGet(x => x.PeerId).Returns(peerId);
            _usernames[username.ToLowerInvariant()] = model.Object;
        }

        public void SetupInvite(string link, IChatInviteReadModel invite) => _invites[link] = invite;
        public void SetupPhone(string phone, IUserReadModel user) => _phones[phone] = user;
        public void SetupMessage(long ownerPeerId, int msgId, IMessageReadModel msg) => _messages[(ownerPeerId, msgId)] = msg;
        public void SetupAlbum(long ownerPeerId, long groupedId, IReadOnlyCollection<IMessageReadModel> msgs) => _albums[(ownerPeerId, groupedId)] = msgs;

        public Mock<IChannelReadModel> SetupChannel(
            long channelId,
            string title,
            string? username = null,
            bool broadcast = true,
            long? photoId = null,
            string? about = null,
            int participantsCount = 42,
            bool noForwards = false,
            bool broadcastMessagesAllowed = false)
        {
            var ch = new Mock<IChannelReadModel>();
            ch.SetupGet(x => x.ChannelId).Returns(channelId);
            ch.SetupGet(x => x.Title).Returns(title);
            ch.SetupGet(x => x.UserName).Returns(username);
            ch.SetupGet(x => x.Broadcast).Returns(broadcast);
            ch.SetupGet(x => x.MegaGroup).Returns(!broadcast);
            ch.SetupGet(x => x.PhotoId).Returns(photoId);
            ch.SetupGet(x => x.About).Returns(about);
            ch.SetupGet(x => x.ParticipantsCount).Returns(participantsCount);
            ch.SetupGet(x => x.NoForwards).Returns(noForwards);
            ch.SetupGet(x => x.BroadcastMessagesAllowed).Returns(broadcastMessagesAllowed);
            ch.SetupGet(x => x.IsDeleted).Returns(false);

            _channels[channelId] = ch.Object;
            if (!string.IsNullOrEmpty(username))
            {
                SetupUsername(username, PeerType.Channel, channelId);
            }

            if (photoId.HasValue)
            {
                SetupPhoto(photoId.Value);
            }

            return ch;
        }

        public Mock<IUserReadModel> SetupUser(
            long userId,
            string firstName,
            string? lastName = null,
            string? username = null,
            bool bot = false,
            long? photoId = null,
            string? about = null,
            bool botHasMainApp = false)
        {
            var u = new Mock<IUserReadModel>();
            u.SetupGet(x => x.UserId).Returns(userId);
            u.SetupGet(x => x.FirstName).Returns(firstName);
            u.SetupGet(x => x.LastName).Returns(lastName);
            u.SetupGet(x => x.UserName).Returns(username);
            u.SetupGet(x => x.Bot).Returns(bot);
            u.SetupGet(x => x.ProfilePhotoId).Returns(photoId);
            u.SetupGet(x => x.About).Returns(about);
            u.SetupGet(x => x.BotHasMainApp).Returns(botHasMainApp);
            u.SetupGet(x => x.IsDeleted).Returns(false);

            _users[userId] = u.Object;
            if (!string.IsNullOrEmpty(username))
            {
                SetupUsername(username, PeerType.User, userId);
            }

            if (photoId.HasValue)
            {
                SetupPhoto(photoId.Value);
            }

            return u;
        }
    }

    [Fact]
    public async Task ConfiguredDomain_NoStaticTMe_ResolvesOnlyConfiguredHostAndBypassesSsrfForLocalDomain()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var harness = new ResolverHarness();
        harness.SetupChannel(800_000_000_001, "Testgram News", username: "tgnews", broadcast: true, photoId: 5001, about: "Official news");

        var resolver = harness.Build(mongo.Database, joinChatDomain: "https://chat.testgram.local", siteName: "Testgram");
        var httpCalls = new List<string>();
        var httpHandler = new DelegateHttpMessageHandler((req, _) =>
        {
            httpCalls.Add(req.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><head><title>External TMe</title></head></html>", Encoding.UTF8, "text/html")
            });
        });

        var scraper = new WebPageScraperService(
            mongo.Database,
            MonitorOf(new WebPageOptions { Enabled = true, AllowPrivateIps = false, SiteName = "Testgram" }),
            NullLogger<WebPageScraperService>.Instance,
            storedFileStorage: null,
            fileReferenceHelper: harness.FileRefHelper.Object,
            commandBus: null,
            httpHandler,
            (_, _) => Task.FromResult(new[] { PublicIp }),
            resolver);

        // 1. Schemeless custom .local host is detected by ExtractFirstUrl and resolved locally without SSRF block.
        scraper.ExtractFirstUrl("Check chat.testgram.local/tgnews now").ShouldBe("https://chat.testgram.local/tgnews");

        var localPage = (await scraper.GetWebPageAsync("https://chat.testgram.local/tgnews", userId: CallerUserId))
            .ShouldBeOfType<Schema.TWebPage>();
        localPage.Type.ShouldBe("telegram_channel");
        localPage.SiteName.ShouldBe("Testgram");
        localPage.Title.ShouldBe("Testgram News");
        localPage.Description.ShouldBe("Official news");
        localPage.Url.ShouldBe("https://chat.testgram.local/tgnews");
        localPage.DisplayUrl.ShouldBe("chat.testgram.local/tgnews");
        localPage.Photo.ShouldBeOfType<TPhoto>().Id.ShouldBe(5001);
        httpCalls.ShouldBeEmpty();

        // 2. Subdomain form (<username>.<configuredHost>) also resolves locally.
        var subPage = (await scraper.GetWebPageAsync("https://tgnews.chat.testgram.local", userId: CallerUserId))
            .ShouldBeOfType<Schema.TWebPage>();
        subPage.Type.ShouldBe("telegram_channel");
        subPage.Title.ShouldBe("Testgram News");
        httpCalls.ShouldBeEmpty();

        // 3. Matching hash returns TWebPageNotModified.
        var notMod = await scraper.GetWebPageAsync("https://chat.testgram.local/tgnews", hash: localPage.Hash, userId: CallerUserId);
        notMod.ShouldBeOfType<TWebPageNotModified>();
        httpCalls.ShouldBeEmpty();

        // 4. Non-existent path on configured domain returns null and makes ZERO external HTTP calls.
        var missing = await scraper.GetWebPageAsync("https://chat.testgram.local/does_not_exist", userId: CallerUserId);
        missing.ShouldBeNull();
        httpCalls.ShouldBeEmpty();

        // 5. Static https://t.me/tgnews is NOT intercepted when JoinChatDomain is chat.testgram.local!
        var externalTme = (await scraper.GetWebPageAsync("https://t.me/tgnews", userId: CallerUserId))
            .ShouldBeOfType<Schema.TWebPage>();
        externalTme.Title.ShouldBe("External TMe");
        httpCalls.ShouldBe(["https://t.me/tgnews"]);
    }

    [Fact]
    public async Task GetConfigHandler_And_Exporters_UseConfiguredJoinChatDomain()
    {
        // GetConfigHandler sets config.MeUrlPrefix from App:JoinChatDomain
        var configConverter = new Mock<IConfigConverter>();
        configConverter.Setup(x => x.ToConfig(It.IsAny<List<DcOption>>(), It.IsAny<int>(), It.IsAny<int>()))
            .Returns(new TConfig { MeUrlPrefix = "https://t.me/", DcOptions = [], DcTxtDomainName = "", ReactionsDefault = new TReactionEmpty() });
        var layeredConfig = new Mock<ILayeredService<IConfigConverter>>();
        layeredConfig.Setup(x => x.GetConverter(It.IsAny<int>())).Returns(configConverter.Object);

        var getConfig = new GetConfigHandler(
            Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions { JoinChatDomain = CustomDomain, ThisDcId = 1, DcOptions = [] }),
            Mock.Of<IDataCenterHelper>(),
            Mock.Of<MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard>(),
            layeredConfig.Object,
            new Mock<IQueryProcessor>(MockBehavior.Strict).Object);

        var cfg = Unwrap<TConfig>(await getConfig.HandleAsync(CreateRequestInput(), new MyTelegram.Schema.Help.RequestGetConfig()));
        cfg.MeUrlPrefix.ShouldBe($"{CustomDomain}/");

        // TelegramDeepLinkHelper formats all link types with JoinChatDomain (and falls back to https://t.me when blank)
        TelegramDeepLinkHelper.GetBoostLink("news", 8001, CustomDomain).ShouldBe($"{CustomDomain}/boost/news");
        TelegramDeepLinkHelper.GetBoostLink(null, 8001, CustomDomain).ShouldBe($"{CustomDomain}/boost?c=8001");
        TelegramDeepLinkHelper.GetConferenceCallLink("abc", CustomDomain).ShouldBe($"{CustomDomain}/call/abc");
        TelegramDeepLinkHelper.GetGroupCallInviteLink("news", "h1", true, CustomDomain).ShouldBe($"{CustomDomain}/news?livestream=h1");
        TelegramDeepLinkHelper.GetChatlistLink("slug1", CustomDomain).ShouldBe($"{CustomDomain}/addlist/slug1");
        TelegramDeepLinkHelper.GetStoryLink("alice", 7, CustomDomain).ShouldBe($"{CustomDomain}/alice/s/7");
        TelegramDeepLinkHelper.GetInvoiceLink("inv1", CustomDomain).ShouldBe($"{CustomDomain}/$inv1");
        TelegramDeepLinkHelper.GetBotStartLink("mybot", "go", CustomDomain).ShouldBe($"{CustomDomain}/mybot?start=go");
        TelegramDeepLinkHelper.GetStoryLink("alice", 7).ShouldBe("https://t.me/alice/s/7");

        // Converted exporters emit configured JoinChatDomain instead of static https://t.me
        using var mongo = EmbeddedMongoServer.Start();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await mongo.Database.GetCollection<StoryDocument>("stories").InsertOneAsync(new StoryDocument
        {
            OwnerPeerId = CallerUserId,
            OwnerPeerType = StoryHelper.PeerTypeUser,
            StoryId = 7,
            Date = now,
            ExpireDate = now + 3600,
            MediaType = StoryHelper.MediaTypePhoto,
            MediaFileId = 100
        });
        var storyAccess = new Mock<IStoryAccessService>();
        storyAccess.Setup(x => x.ResolveReadablePeerAsync(It.IsAny<IInputPeer>(), CallerUserId))
            .ReturnsAsync((CallerUserId, StoryHelper.PeerTypeUser));
        storyAccess.Setup(x => x.GetViewerContextAsync(CallerUserId, It.IsAny<IEnumerable<long>?>()))
            .ReturnsAsync(new StoryViewerContext { UserId = CallerUserId });
        var aliceUser = new Mock<IUserReadModel>();
        aliceUser.SetupGet(x => x.UserName).Returns("alice");
        var userApp = new Mock<IUserAppService>();
        userApp.Setup(x => x.GetAsync(It.IsAny<long?>())).ReturnsAsync(aliceUser.Object);

        var exportStory = new ExportStoryLinkHandler(
            mongo.Database,
            userApp.Object,
            Mock.Of<IChannelAppService>(),
            storyAccess.Object,
            MonitorOf(new MyTelegramMessengerServerOptions { JoinChatDomain = CustomDomain }));
        var storyLink = Unwrap<MyTelegram.Schema.TExportedStoryLink>(await exportStory.HandleAsync(
            CreateRequestInput(),
            new MyTelegram.Schema.Stories.RequestExportStoryLink { Peer = new TInputPeerSelf(), Id = 7 }));
        storyLink.Link.ShouldBe($"{CustomDomain}/alice/s/7");

        var filterQp = new Mock<IQueryProcessor>();
        filterQp.Setup(x => x.ProcessAsync(It.IsAny<GetDialogFilterByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IDialogFilterReadModel>());
        var chatlistStore = new Mock<IChatlistInviteStore>();
        chatlistStore.Setup(x => x.GetByFilterAsync(CallerUserId, 2, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ChatlistInviteDocument { Slug = "slug1", Title = "Work", PeerIds = [], PeerTypes = [] }]);
        var chatConv = new Mock<IChatConverterService>();
        chatConv.Setup(x => x.GetChannelListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(), It.IsAny<IReadOnlyCollection<IChannelMemberReadModel>?>()))
            .ReturnsAsync([]);
        var userConv = new Mock<IUserConverterService>();
        userConv.Setup(x => x.GetUserListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(), false, false))
            .ReturnsAsync([]);
        var getChatlistInvites = new GetExportedInvitesHandler(
            filterQp.Object,
            chatlistStore.Object,
            chatConv.Object,
            userConv.Object,
            MonitorOf(new MyTelegramMessengerServerOptions { JoinChatDomain = CustomDomain }));
        var chatlistInvites = Unwrap<MyTelegram.Schema.Chatlists.TExportedInvites>(await getChatlistInvites.HandleAsync(
            CreateRequestInput(),
            new MyTelegram.Schema.Chatlists.RequestGetExportedInvites { Chatlist = new TInputChatlistDialogFilter { FilterId = 2 } }));
        chatlistInvites.Invites.ShouldHaveSingleItem().Url.ShouldBe($"{CustomDomain}/addlist/slug1");

        var botUser = new Mock<IUserReadModel>();
        botUser.SetupGet(x => x.Bot).Returns(true);
        var invoiceQp = new Mock<IQueryProcessor>();
        invoiceQp.Setup(x => x.ProcessAsync(It.IsAny<GetUserByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(botUser.Object);
        var exportInvoice = new ExportInvoiceHandler(
            mongo.Database,
            invoiceQp.Object,
            Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions { JoinChatDomain = CustomDomain }));
        var invoiceRes = Unwrap<MyTelegram.Schema.Payments.TExportedInvoice>(await exportInvoice.HandleAsync(
            CreateRequestInput(),
            new MyTelegram.Schema.Payments.RequestExportInvoice
            {
                InvoiceMedia = new TInputMediaInvoice
                {
                    Title = "Stars Item",
                    Description = "Test",
                    Payload = new byte[] { 1, 2, 3 },
                    Invoice = new TInvoice
                    {
                        Currency = "XTR",
                        Prices = [new TLabeledPrice { Label = "Stars", Amount = 10 }]
                    }
                }
            }));
        invoiceRes.Url.ShouldStartWith($"{CustomDomain}/$");

        // GroupCallStateHelper matches custom-domain conference InviteLink by slug
        await mongo.Database.GetCollection<GroupCallDocument>("group_calls").InsertOneAsync(new GroupCallDocument
        {
            Id = 9991,
            CallId = 9991,
            Conference = true,
            InviteLink = $"{CustomDomain}/call/custom_slug_99"
        });
        var matchedCall = await mongo.Database.GetCollection<GroupCallDocument>("group_calls")
            .Find(GroupCallStateHelper.Filter(new TInputGroupCallSlug { Slug = "custom_slug_99" }, CallerUserId))
            .FirstOrDefaultAsync();
        matchedCall.ShouldNotBeNull();
        matchedCall.CallId.ShouldBe(9991);
    }

    [Fact]
    public async Task ResolvesUsersBotsInvitesDirectBoostsMiniAppsAndContacts()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var harness = new ResolverHarness();

        harness.SetupChannel(800_000_000_010, "Broadcast Hub", username: "hub", broadcast: true, photoId: 101, about: "Hub bio", broadcastMessagesAllowed: true);
        harness.SetupChannel(800_000_000_011, "Dev Group", username: "devgrp", broadcast: false, photoId: 102, about: "Group bio");
        harness.SetupUser(2001, "Alice", "Smith", username: "alice", bot: false, photoId: 201, about: "Engineer");
        harness.SetupUser(2002, "Helper", "Bot", username: "helperbot", bot: true, photoId: 202, about: "Helpful bot", botHasMainApp: true);

        // Chat invites (regular and request_needed, plus revoked)
        var normalInvite = new Mock<IChatInviteReadModel>();
        normalInvite.SetupGet(x => x.PeerId).Returns(800_000_000_011);
        normalInvite.SetupGet(x => x.RequestNeeded).Returns(false);
        normalInvite.SetupGet(x => x.Revoked).Returns(false);
        harness.SetupInvite("GroupInviteHash1", normalInvite.Object);

        var reqInvite = new Mock<IChatInviteReadModel>();
        reqInvite.SetupGet(x => x.PeerId).Returns(800_000_000_010);
        reqInvite.SetupGet(x => x.RequestNeeded).Returns(true);
        reqInvite.SetupGet(x => x.Revoked).Returns(false);
        harness.SetupInvite("ChanReqHash2", reqInvite.Object);

        var revokedInvite = new Mock<IChatInviteReadModel>();
        revokedInvite.SetupGet(x => x.PeerId).Returns(800_000_000_010);
        revokedInvite.SetupGet(x => x.Revoked).Returns(true);
        harness.SetupInvite("RevokedHash3", revokedInvite.Object);

        // Direct link Mini App
        var appPhoto = MakePhoto(301);
        var botAppDoc = new BsonDocument
        {
            ["bot_id"] = 2002L,
            ["app_id"] = 9001L,
            ["access_hash"] = 9002L,
            ["short_name"] = "shop",
            ["title"] = "Mini Shop",
            ["description"] = "Buy cool stuff",
            ["photo"] = new BsonBinaryData(new TMessageMediaPhoto { Photo = appPhoto }.ToBytes()!),
            ["hash"] = 123L
        };
        harness.BotAppStore.Setup(x => x.ResolveAsync(It.IsAny<IInputBotApp>(), It.IsAny<Func<IInputUser, long?>>()))
            .ReturnsAsync(new BotAppLookup(2002, botAppDoc));
        harness.BotAppStore.Setup(x => x.ToBotApp(botAppDoc))
            .Returns(new MyTelegram.Schema.TBotApp { Id = 9001, AccessHash = 9002, ShortName = "shop", Title = "Mini Shop", Description = "Buy cool stuff", Photo = appPhoto, Hash = 123 });

        // Business chat link & contact token & phone
        harness.BusinessChatLinkStore.Setup(x => x.ParseSlug("biz1")).Returns("biz1");
        harness.BusinessChatLinkStore.Setup(x => x.GetAsync("biz1"))
            .ReturnsAsync(new BusinessChatLinkItem(2001, "biz1", "Support", "Hello from business!", null, 0));

        await mongo.Database.GetCollection<BsonDocument>("contact_tokens").InsertOneAsync(new BsonDocument
        {
            ["_id"] = "tok_valid",
            ["UserId"] = 2001L,
            ["Expires"] = (int)DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()
        });

        harness.SetupPhone("15551234567", (await harness.UserAppService.Object.GetAsync((long?)2001))!);

        var resolver = harness.Build(mongo.Database);

        // User with ?profile preserved
        var userPage = RoundTripWebPage((await resolver.ResolveAsync($"{CustomDomain}/alice?profile", userId: CallerUserId)).ShouldBeOfType<Schema.TWebPage>());
        userPage.Type.ShouldBe("telegram_user");
        userPage.Title.ShouldBe("Alice Smith");
        userPage.Url.ShouldContain("?profile");
        userPage.Photo.ShouldBeOfType<TPhoto>().Id.ShouldBe(201);

        // Bot, BotInvite, Direct BotApp, Main BotApp, NewBot
        (await resolver.ResolveAsync($"{CustomDomain}/helperbot?start=hi", userId: CallerUserId))
            .ShouldBeOfType<Schema.TWebPage>().Type.ShouldBe("telegram_bot");

        (await resolver.ResolveAsync($"{CustomDomain}/helperbot?startgroup=1", userId: CallerUserId))
            .ShouldBeOfType<Schema.TWebPage>().Type.ShouldBe("telegram_botinvite");

        var directApp = RoundTripWebPage((await resolver.ResolveAsync($"{CustomDomain}/helperbot/shop?startapp=x", userId: CallerUserId)).ShouldBeOfType<Schema.TWebPage>());
        directApp.Type.ShouldBe("telegram_botapp");
        directApp.Title.ShouldBe("Mini Shop");
        directApp.Photo.ShouldBeOfType<TPhoto>().Id.ShouldBe(301);

        (await resolver.ResolveAsync($"{CustomDomain}/helperbot?startapp=home", userId: CallerUserId))
            .ShouldBeOfType<Schema.TWebPage>().Type.ShouldBe("telegram_botapp");

        var newBot = (await resolver.ResolveAsync($"{CustomDomain}/newbot/helperbot/child_bot?name=Child%20Bot", userId: CallerUserId))
            .ShouldBeOfType<Schema.TWebPage>();
        newBot.Type.ShouldBe("telegram_newbot");
        newBot.Title.ShouldBe("Child Bot");

        // Invites (+hash & /joinchat/hash)
        (await resolver.ResolveAsync($"{CustomDomain}/+GroupInviteHash1", userId: CallerUserId))
            .ShouldBeOfType<Schema.TWebPage>().Type.ShouldBe("telegram_megagroup");

        (await resolver.ResolveAsync($"{CustomDomain}/joinchat/ChanReqHash2", userId: CallerUserId))
            .ShouldBeOfType<Schema.TWebPage>().Type.ShouldBe("telegram_channel_request");

        (await resolver.ResolveAsync($"{CustomDomain}/+RevokedHash3", userId: CallerUserId)).ShouldBeNull();

        // Channel direct & boosts
        (await resolver.ResolveAsync($"{CustomDomain}/hub?direct", userId: CallerUserId))
            .ShouldBeOfType<Schema.TWebPage>().Type.ShouldBe("telegram_channel_direct");

        (await resolver.ResolveAsync($"{CustomDomain}/boost/hub", userId: CallerUserId))
            .ShouldBeOfType<Schema.TWebPage>().Type.ShouldBe("telegram_channel_boost");

        (await resolver.ResolveAsync($"{CustomDomain}/devgrp?boost", userId: CallerUserId))
            .ShouldBeOfType<Schema.TWebPage>().Type.ShouldBe("telegram_group_boost");

        // Contact token, business chat link, phone link
        (await resolver.ResolveAsync($"{CustomDomain}/contact/tok_valid", userId: CallerUserId))
            .ShouldBeOfType<Schema.TWebPage>().Type.ShouldBe("telegram_user");

        var bizPage = (await resolver.ResolveAsync($"{CustomDomain}/m/biz1", userId: CallerUserId))
            .ShouldBeOfType<Schema.TWebPage>();
        bizPage.Type.ShouldBe("telegram_user");
        bizPage.Description.ShouldBe("Hello from business!");

        (await resolver.ResolveAsync($"{CustomDomain}/+15551234567", userId: CallerUserId))
            .ShouldBeOfType<Schema.TWebPage>().Type.ShouldBe("telegram_user");
    }

    [Fact]
    public async Task ResolvesNftGiftCollectionAuctionStickersStoriesThemesWallpapersChatlistCallsGiftcodes()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var harness = new ResolverHarness();
        harness.SetupUser(3001, "Bob", username: "bob", photoId: 301);
        harness.SetupChannel(800_000_000_020, "Live Channel", username: "livechan", broadcast: true, photoId: 302);
        harness.SetupChannel(800_000_000_021, "Voice Group", username: "voicegrp", broadcast: false, photoId: 303);

        // 1. Unique Star Gift (NFT)
        var modelDoc = MakeStickerDoc(4001);
        await mongo.Database.GetCollection<UniqueStarGiftDocument>("unique-star-gifts").InsertOneAsync(new UniqueStarGiftDocument
        {
            UniqueId = 7001,
            GiftId = 8001,
            Title = "Plush Pepe",
            Slug = "PlushPepe-1",
            Num = 1,
            OwnerUserId = 3001,
            FromUserId = 3002,
            OriginalRecipientUserId = 3001,
            Date = 1_700_000_000,
            AvailabilityIssued = 10,
            AvailabilityTotal = 100,
            Attributes =
            [
                new UniqueGiftAttribute { Type = "model", Name = "Gold", RarityPermille = 50, DocumentId = modelDoc.Id, DocumentAccessHash = modelDoc.AccessHash, MimeType = "application/x-tgsticker", DocumentSize = 2048, DcId = 2 },
                new UniqueGiftAttribute { Type = "pattern", Name = "Crown", RarityPermille = 50, DocumentId = 4002, DocumentAccessHash = 4202, MimeType = "application/x-tgsticker", DocumentSize = 1024, DcId = 2 },
                new UniqueGiftAttribute { Type = "backdrop", Name = "Azure", RarityPermille = 100, BackdropId = 2, CenterColor = 0x2980B9, EdgeColor = 0x1A5276, PatternColor = 0x3498DB, TextColor = 0xFFFFFF }
            ]
        });

        // 2. Gift Collection
        harness.StarGiftCollectionService
            .Setup(x => x.GetPreviewAsync(It.Is<StarGiftOwner>(o => o.UserId == 3001), 5, 4, It.IsAny<CancellationToken>()))
            .ReturnsAsync((
                new StarGiftCollectionDocument { CollectionId = 5, OwnerUserId = 3001, Title = "Rare Pepes", Items = [new StarGiftCollectionItem { Slug = "PlushPepe-1" }] },
                new List<IDocument> { modelDoc }));

        // 3. Gift Auction
        await mongo.Database.GetCollection<StarGiftDocument>("star-gifts").InsertOneAsync(new StarGiftDocument
        {
            GiftId = 8002,
            Stars = 500,
            ConvertStars = 400,
            Title = "Auction Hat",
            Limited = true,
            AvailabilityTotal = 100,
            AvailabilityRemains = 50,
            IsAuction = true,
            AuctionSlug = "hat-auction",
            GiftsPerRound = 10,
            AuctionStartDate = 1_700_000_000,
            DocumentId = 4010,
            DocumentAccessHash = 4210,
            DocumentSize = 1024,
            DcId = 2
        });
        await mongo.Database.GetCollection<AuctionDocument>(StarGiftAuctionService.AuctionsCollection).InsertOneAsync(new AuctionDocument
        {
            GiftId = 8002,
            Slug = "hat-auction",
            StartDate = 1_700_000_000,
            EndDate = 1_800_000_000,
            GiftsLeft = 25,
            GiftsPerRound = 10,
            TotalRounds = 5
        });

        // 4. Sticker & Custom Emoji sets
        var emojiSetDoc = new BsonDocument
        {
            ["StickerSetId"] = 6001L,
            ["Title"] = "Cool Emojis",
            ["ShortName"] = "cool_emojis",
            ["Emojis"] = true,
            ["TextColor"] = true,
            ["Count"] = 20,
            ["DocumentIds"] = new BsonArray { 5001L, 5002L }
        };
        harness.StickerSetStore.Setup(x => x.FindByShortNameAsync("cool_emojis", It.IsAny<CancellationToken>()))
            .ReturnsAsync(emojiSetDoc);
        harness.StickerSetMapper.Setup(x => x.BuildPreviewDocumentsAsync(emojiSetDoc, 4, It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeStickerDoc(5001, isEmoji: true), MakeStickerDoc(5002, isEmoji: true)]);

        // 5. Story + Live Story + Story Album
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await mongo.Database.GetCollection<StoryDocument>("stories").InsertManyAsync(
        [
            new StoryDocument
            {
                OwnerPeerId = 3001,
                OwnerPeerType = StoryHelper.PeerTypeUser,
                StoryId = 12,
                Date = now - 60,
                ExpireDate = now + 3600,
                Caption = "Sunny day!",
                MediaType = StoryHelper.MediaTypePhoto,
                MediaFileId = 6101,
                MediaAccessHash = 6201,
                MediaDcId = 2
            },
            new StoryDocument
            {
                OwnerPeerId = 3001,
                OwnerPeerType = StoryHelper.PeerTypeUser,
                StoryId = 13,
                Date = now - 30,
                ExpireDate = now + 3600,
                IsLive = true,
                Caption = "Live now!",
                MediaType = 2,
                GroupCallId = 7101,
                GroupCallAccessHash = 7201
            }
        ]);
        var storyPhotoModel = new Mock<IPhotoReadModel>();
        storyPhotoModel.SetupGet(x => x.PhotoId).Returns(6101);
        storyPhotoModel.SetupGet(x => x.AccessHash).Returns(6201);
        storyPhotoModel.SetupGet(x => x.DcId).Returns(2);
        storyPhotoModel.SetupGet(x => x.Sizes2).Returns([new TPhotoSize { Type = "m", W = 160, H = 160, Size = 1024 }]);
        harness.StoryResponseBuilder.Setup(x => x.GetStoryPhotosAsync(It.IsAny<IEnumerable<StoryDocument>>()))
            .ReturnsAsync(new Dictionary<long, IPhotoReadModel> { [6101] = storyPhotoModel.Object });
        harness.StoryAlbumService.Setup(x => x.GetAlbumAsync(3001, StoryHelper.PeerTypeUser, 3))
            .ReturnsAsync(new StoryAlbumDocument { AlbumId = 3, OwnerPeerId = 3001, OwnerPeerType = StoryHelper.PeerTypeUser, Title = "Trips" });
        harness.StoryAlbumService.Setup(x => x.ToStoryAlbumAsync(It.IsAny<StoryAlbumDocument>()))
            .ReturnsAsync(new TStoryAlbum { AlbumId = 3, Title = "Trips", IconPhoto = MakePhoto(6102) });

        // 6. Theme & Wallpapers
        var androidThemeDoc = new TDocument { Id = 701, AccessHash = 702, FileReference = new byte[] { 1, 2 }, Date = 1_700_000_000, MimeType = "application/x-tgtheme-android", Size = 512, DcId = 2, Attributes = [] };
        var desktopThemeDoc = new TDocument { Id = 703, AccessHash = 704, FileReference = new byte[] { 1, 2 }, Date = 1_700_000_000, MimeType = "application/x-tgtheme-tdesktop", Size = 512, DcId = 2, Attributes = [] };
        harness.CloudThemeService.Setup(x => x.GetThemeForWebPageAsync("dark_ocean", CallerUserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ThemeWebPageData("Dark Ocean", "dark_ocean", [androidThemeDoc, desktopThemeDoc], new TThemeSettings { BaseTheme = new TBaseThemeNight(), AccentColor = 0x112233 }));

        var wpDoc = new TDocument { Id = 801, AccessHash = 802, FileReference = new byte[] { 1, 2 }, Date = 1_700_000_000, MimeType = "application/x-tgwallpattern", Size = 1024, DcId = 2, Attributes = [] };
        var wpRow = new WallPaperRow(1, 2, "stars_pattern", 801, false, true, false, false, true, 0, 0, null);
        harness.WallPaperCatalog.Setup(x => x.FindBySlugAsync("stars_pattern")).ReturnsAsync(wpRow);
        harness.WallPaperCatalog.Setup(x => x.BuildAsync(wpRow, CallerUserId, null))
            .ReturnsAsync(new TWallPaper { Id = 1, AccessHash = 2, Slug = "stars_pattern", Pattern = true, Document = wpDoc });

        // 7. Chatlist folder
        harness.ChatlistInviteStore.Setup(x => x.GetBySlugAsync("myfolder", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatlistInviteDocument { Slug = "myfolder", Title = "Work Chats", PeerIds = [800_000_000_020, 800_000_000_021], PeerTypes = ["Channel", "Channel"] });

        // 8. Conference call & Group calls
        await mongo.Database.GetCollection<GroupCallDocument>("group_calls").InsertManyAsync(
        [
            new GroupCallDocument { Id = 9001, CallId = 9001, Conference = true, Active = true, InviteHash = "conf_slug", Title = "Weekly Sync" },
            new GroupCallDocument { Id = 9002, CallId = 9002, PeerId = 800_000_000_020, PeerType = (int)PeerType.Channel, Broadcast = true, Active = true, InviteHash = "livehash", Title = "Townhall Live" }
        ]);

        // 9. Giftcode
        await mongo.Database.GetCollection<BsonDocument>(GiveawayDocumentReader.GiftCodesCollectionName).InsertOneAsync(new BsonDocument
        {
            ["Slug"] = "prem_slug_1",
            ["Months"] = 6
        });

        var resolver = harness.Build(mongo.Database);

        // Assertions + TL wire round-trip
        var nft = RoundTripWebPage((await resolver.ResolveAsync($"{CustomDomain}/nft/PlushPepe-1", userId: CallerUserId)).ShouldBeOfType<Schema.TWebPage>());
        nft.Type.ShouldBe("telegram_nft");
        nft.SiteName.ShouldBe("Testgram");
        nft.Title.ShouldBe("Plush Pepe #1");
        nft.Attributes.ShouldHaveSingleItem().ShouldBeOfType<TWebPageAttributeUniqueStarGift>().Gift.ShouldBeOfType<TStarGiftUnique>().Slug.ShouldBe("PlushPepe-1");

        var col = RoundTripWebPage((await resolver.ResolveAsync($"{CustomDomain}/bob/c/5", userId: CallerUserId)).ShouldBeOfType<Schema.TWebPage>());
        col.Type.ShouldBe("telegram_collection");
        col.Title.ShouldBe("Rare Pepes");
        col.Attributes.ShouldHaveSingleItem().ShouldBeOfType<TWebPageAttributeStarGiftCollection>().Icons.Count.ShouldBe(1);

        var auction = RoundTripWebPage((await resolver.ResolveAsync($"{CustomDomain}/auction/hat-auction", userId: CallerUserId)).ShouldBeOfType<Schema.TWebPage>());
        auction.Type.ShouldBe("telegram_auction");
        var auctionAttr = auction.Attributes.ShouldHaveSingleItem().ShouldBeOfType<TWebPageAttributeStarGiftAuction>();
        auctionAttr.EndDate.ShouldBe(1_800_000_000);
        auctionAttr.Gift.ShouldBeOfType<TStarGift>().Title.ShouldBe("Auction Hat");

        var stickers = RoundTripWebPage((await resolver.ResolveAsync($"{CustomDomain}/addemoji/cool_emojis", userId: CallerUserId)).ShouldBeOfType<Schema.TWebPage>());
        stickers.Type.ShouldBe("telegram_stickerset");
        var ssAttr = stickers.Attributes.ShouldHaveSingleItem().ShouldBeOfType<TWebPageAttributeStickerSet>();
        ssAttr.Emojis.ShouldBeTrue();
        ssAttr.TextColor.ShouldBeTrue();
        ssAttr.Stickers.Count.ShouldBe(2);

        var story = RoundTripWebPage((await resolver.ResolveAsync($"{CustomDomain}/bob/s/12", userId: CallerUserId)).ShouldBeOfType<Schema.TWebPage>());
        story.Type.ShouldBe("telegram_story");
        var storyAttr = story.Attributes.ShouldHaveSingleItem().ShouldBeOfType<TWebPageAttributeStory>();
        storyAttr.Id.ShouldBe(12);
        storyAttr.Story.ShouldBeOfType<TStoryItem>().Caption.ShouldBe("Sunny day!");

        var liveStory = RoundTripWebPage((await resolver.ResolveAsync($"{CustomDomain}/bob/s/live", userId: CallerUserId)).ShouldBeOfType<Schema.TWebPage>());
        liveStory.Type.ShouldBe("telegram_story_live");

        var storyAlbum = RoundTripWebPage((await resolver.ResolveAsync($"{CustomDomain}/bob/a/3", userId: CallerUserId)).ShouldBeOfType<Schema.TWebPage>());
        storyAlbum.Type.ShouldBe("telegram_story_album");
        storyAlbum.Photo.ShouldBeOfType<TPhoto>().Id.ShouldBe(6102);

        var theme = RoundTripWebPage((await resolver.ResolveAsync($"{CustomDomain}/addtheme/dark_ocean", userId: CallerUserId)).ShouldBeOfType<Schema.TWebPage>());
        theme.Type.ShouldBe("telegram_theme");
        var themeAttr = theme.Attributes.ShouldHaveSingleItem().ShouldBeOfType<TWebPageAttributeTheme>();
        themeAttr.Documents!.Count.ShouldBe(2);
        themeAttr.Settings.ShouldNotBeNull();

        var solidBg = RoundTripWebPage((await resolver.ResolveAsync($"{CustomDomain}/bg/112233-445566?rotation=45", userId: CallerUserId)).ShouldBeOfType<Schema.TWebPage>());
        solidBg.Type.ShouldBe("telegram_background");
        solidBg.Document.ShouldBeNull();
        solidBg.Url.ShouldContain("rotation=45");

        var patternBg = RoundTripWebPage((await resolver.ResolveAsync($"{CustomDomain}/bg/stars_pattern?intensity=30&bg_color=aabbcc", userId: CallerUserId)).ShouldBeOfType<Schema.TWebPage>());
        patternBg.Type.ShouldBe("telegram_background");
        patternBg.Document.ShouldBeOfType<TDocument>().Id.ShouldBe(801);
        patternBg.Photo.ShouldBeNull();

        var chatlist = RoundTripWebPage((await resolver.ResolveAsync($"{CustomDomain}/addlist/myfolder", userId: CallerUserId)).ShouldBeOfType<Schema.TWebPage>());
        chatlist.Type.ShouldBe("telegram_chatlist");
        chatlist.Title.ShouldBe("Work Chats");
        chatlist.Description.ShouldBe("2 chats");

        var conf = RoundTripWebPage((await resolver.ResolveAsync($"{CustomDomain}/call/conf_slug", userId: CallerUserId)).ShouldBeOfType<Schema.TWebPage>());
        conf.Type.ShouldBe("telegram_call");
        conf.Title.ShouldBe("Weekly Sync");

        var live = RoundTripWebPage((await resolver.ResolveAsync($"{CustomDomain}/livechan?livestream=livehash", userId: CallerUserId)).ShouldBeOfType<Schema.TWebPage>());
        live.Type.ShouldBe("telegram_livestream");
        live.Title.ShouldBe("Townhall Live");

        (await resolver.ResolveAsync($"{CustomDomain}/voicegrp?videochat", userId: CallerUserId))
            .ShouldBeOfType<Schema.TWebPage>().Type.ShouldBe("telegram_videochat");

        (await resolver.ResolveAsync($"{CustomDomain}/voicegrp?voicechat", userId: CallerUserId))
            .ShouldBeOfType<Schema.TWebPage>().Type.ShouldBe("telegram_voicechat");

        var giftCode = RoundTripWebPage((await resolver.ResolveAsync($"{CustomDomain}/giftcode/prem_slug_1", userId: CallerUserId)).ShouldBeOfType<Schema.TWebPage>());
        giftCode.Type.ShouldBe("telegram_giftcode");
        giftCode.Title.ShouldBe("Testgram Premium");

        // Unimplemented /addstyle/{slug} returns null (no stub)
        (await resolver.ResolveAsync($"{CustomDomain}/addstyle/formal", userId: CallerUserId)).ShouldBeNull();
    }

    [Fact]
    public async Task ResolvesSingleMessageAndAlbumAndEnforcesPrivateChannelMembership()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var harness = new ResolverHarness();
        harness.SetupChannel(800_000_000_030, "Public Blog", username: "pubblog", broadcast: true);
        harness.SetupChannel(800_000_000_031, "Secret Club", username: null, broadcast: true);

        var photo1 = MakePhoto(901);
        var video1 = MakeVideoDoc(902);
        var msg1 = new Mock<IMessageReadModel>();
        msg1.SetupGet(x => x.MessageId).Returns(10);
        msg1.SetupGet(x => x.OwnerPeerId).Returns(800_000_000_030);
        msg1.SetupGet(x => x.Message).Returns("Album caption");
        msg1.SetupGet(x => x.GroupedId).Returns(555L);
        msg1.SetupGet(x => x.Media2).Returns(new TMessageMediaPhoto { Photo = photo1 });
        msg1.SetupGet(x => x.Post).Returns(true);

        var msg2 = new Mock<IMessageReadModel>();
        msg2.SetupGet(x => x.MessageId).Returns(11);
        msg2.SetupGet(x => x.OwnerPeerId).Returns(800_000_000_030);
        msg2.SetupGet(x => x.GroupedId).Returns(555L);
        msg2.SetupGet(x => x.Media2).Returns(new TMessageMediaDocument { Document = video1 });
        msg2.SetupGet(x => x.Post).Returns(true);

        harness.SetupMessage(800_000_000_030, 10, msg1.Object);
        harness.SetupAlbum(800_000_000_030, 555L, [msg1.Object, msg2.Object]);

        var secretMsg = new Mock<IMessageReadModel>();
        secretMsg.SetupGet(x => x.MessageId).Returns(20);
        secretMsg.SetupGet(x => x.OwnerPeerId).Returns(800_000_000_031);
        secretMsg.SetupGet(x => x.Message).Returns("Confidential post");
        harness.SetupMessage(800_000_000_031, 20, secretMsg.Object);

        harness.ChannelAppService.Setup(x => x.IsChannelMemberAsync(CallerUserId, 800_000_000_031)).ReturnsAsync(true);
        harness.ChannelAppService.Setup(x => x.IsChannelMemberAsync(9999, 800_000_000_031)).ReturnsAsync(false);

        var resolver = harness.Build(mongo.Database);

        // Grouped album -> telegram_album with TPageBlockCollage
        var album = RoundTripWebPage((await resolver.ResolveAsync($"{CustomDomain}/pubblog/10", userId: CallerUserId)).ShouldBeOfType<Schema.TWebPage>());
        album.Type.ShouldBe("telegram_album");
        album.Photo.ShouldBeOfType<TPhoto>().Id.ShouldBe(901);
        var page = album.CachedPage.ShouldBeOfType<TPage>();
        page.Photos.Count.ShouldBe(1);
        page.Documents.Count.ShouldBe(1);
        page.Blocks.ShouldHaveSingleItem().ShouldBeOfType<TPageBlockCollage>().Items.Count.ShouldBe(2);

        // ?single forces single telegram_message without cached_page
        var single = RoundTripWebPage((await resolver.ResolveAsync($"{CustomDomain}/pubblog/10?single", userId: CallerUserId)).ShouldBeOfType<Schema.TWebPage>());
        single.Type.ShouldBe("telegram_message");
        single.CachedPage.ShouldBeNull();
        single.Description.ShouldBe("Album caption");

        // Private /c/{channelId}/{msgId}: allowed for member, hidden from non-member
        var memberView = (await resolver.ResolveAsync($"{CustomDomain}/c/800000000031/20", userId: CallerUserId))
            .ShouldBeOfType<Schema.TWebPage>();
        memberView.Type.ShouldBe("telegram_message");
        memberView.Description.ShouldBe("Confidential post");

        (await resolver.ResolveAsync($"{CustomDomain}/c/800000000031/20", userId: 9999)).ShouldBeNull();
    }

    [Fact]
    public async Task WebPageHandlers_PopulateReferencedUsersAndChats_And_PeerReferencesRecognizeWebPages()
    {
        var nftPage = new Schema.TWebPage
        {
            Id = 500,
            Url = $"{CustomDomain}/nft/PlushPepe-1",
            DisplayUrl = "links.testgram.example/nft/PlushPepe-1",
            Hash = 42,
            Type = "telegram_nft",
            SiteName = "Testgram",
            Title = "Plush Pepe #1",
            Attributes =
            [
                new TWebPageAttributeUniqueStarGift
                {
                    Gift = new TStarGiftUnique
                    {
                        Id = 7001,
                        GiftId = 8001,
                        Title = "Plush Pepe",
                        Slug = "PlushPepe-1",
                        Num = 1,
                        OwnerId = new TPeerUser { UserId = 4001 },
                        HostId = new TPeerChannel { ChannelId = 800_000_000_099 },
                        Attributes =
                        [
                            new TStarGiftAttributeOriginalDetails
                            {
                                SenderId = new TPeerUser { UserId = 4002 },
                                RecipientId = new TPeerUser { UserId = 4001 },
                                Date = 1_700_000_000
                            }
                        ]
                    }
                }
            ]
        };

        var scraper = new Mock<IWebPageScraperService>();
        scraper.Setup(x => x.NormalizeUrl(nftPage.Url)).Returns(nftPage.Url);
        scraper.Setup(x => x.ExtractFirstUrl(It.IsAny<string>(), It.IsAny<IList<IMessageEntity>?>())).Returns(nftPage.Url);
        scraper.Setup(x => x.GetWebPageAsync(nftPage.Url, 0, CallerUserId, It.IsAny<CancellationToken>())).ReturnsAsync(nftPage);

        var userConv = new Mock<IUserConverterService>();
        userConv.Setup(x => x.GetUserListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(), false, false))
            .ReturnsAsync((IRequestWithAccessHashKeyId _, List<long> ids, bool _, bool _) =>
                ids.Select(id => new TUser { Id = id, FirstName = $"U{id}" }).ToList());

        var chatConv = new Mock<IChatConverterService>();
        chatConv.Setup(x => x.GetChannelListAsync(It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<List<long>>(), It.IsAny<IReadOnlyCollection<IChannelMemberReadModel>?>()))
            .ReturnsAsync((IRequestWithAccessHashKeyId _, List<long> ids, IReadOnlyCollection<IChannelMemberReadModel>? _) =>
                ids.Select(id => (IChat)new TChannel { Id = id, Title = $"Ch{id}", Photo = new TChatPhotoEmpty() }).ToList());

        var getWebPage = new GetWebPageHandler(scraper.Object, userConv.Object, chatConv.Object);
        var wpRes = Unwrap<MyTelegram.Schema.Messages.TWebPage>(
            await getWebPage.HandleAsync(CreateRequestInput(), new RequestGetWebPage { Url = nftPage.Url }));
        wpRes.Users.Select(u => u.Id).OrderBy(x => x).ShouldBe([4001L, 4002L]);
        wpRes.Chats.Select(c => c.Id).ShouldBe([800_000_000_099L]);

        var getPreview = new GetWebPagePreviewHandler(scraper.Object, userConv.Object, chatConv.Object);
        var prevRes = Unwrap<TWebPagePreview>(
            await getPreview.HandleAsync(CreateRequestInput(), new RequestGetWebPagePreview { Message = $"Look at {nftPage.Url}" }));
        prevRes.Users.Select(u => u.Id).OrderBy(x => x).ShouldBe([4001L, 4002L]);
        prevRes.Chats.Select(c => c.Id).ShouldBe([800_000_000_099L]);

        // MessagePeerReferences recognizes users & channels inside TMessageMediaWebPage
        var msg = new Mock<IMessageReadModel>();
        msg.SetupGet(x => x.Media2).Returns(new TMessageMediaWebPage { Webpage = nftPage });
        MessagePeerReferences.ReferencesUser(msg.Object, 4001).ShouldBeTrue();
        MessagePeerReferences.ReferencesUser(msg.Object, 4002).ShouldBeTrue();
        MessagePeerReferences.ReferencesChannel(msg.Object, 800_000_000_099).ShouldBeTrue();
    }

    [Fact]
    public async Task EditMessageHandler_ClearsOrRefreshesWebPagePreview()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var published = new List<EditOutboxMessageCommand>();
        var commandBus = new Mock<ICommandBus>();
        commandBus.Setup(x => x.PublishAsync(It.IsAny<ICommand<MessageAggregate, MessageId, IExecutionResult>>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<MessageAggregate, MessageId, IExecutionResult>, CancellationToken>((cmd, _) =>
            {
                if (cmd is EditOutboxMessageCommand editCmd)
                {
                    published.Add(editCmd);
                }
            })
            .ReturnsAsync(Mock.Of<IExecutionResult>());

        var existingPage = new Schema.TWebPage { Id = 1, Url = $"{CustomDomain}/old", DisplayUrl = "links.testgram.example/old", Hash = 1 };
        var newPage = new Schema.TWebPage { Id = 2, Url = $"{CustomDomain}/newchan", DisplayUrl = "links.testgram.example/newchan", Hash = 2, Type = "telegram_channel", Title = "New Chan" };

        var storedMsg = new Mock<IMessageReadModel>();
        storedMsg.SetupGet(x => x.MessageId).Returns(10);
        storedMsg.SetupGet(x => x.SenderUserId).Returns(CallerUserId);
        storedMsg.SetupGet(x => x.OwnerPeerId).Returns(CallerUserId);
        storedMsg.SetupGet(x => x.ToPeerType).Returns(PeerType.User);
        storedMsg.SetupGet(x => x.ToPeerId).Returns(2002);
        storedMsg.SetupGet(x => x.Date).Returns((int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        storedMsg.SetupGet(x => x.Message).Returns($"{CustomDomain}/old");
        storedMsg.SetupGet(x => x.Media2).Returns(new TMessageMediaWebPage { Webpage = existingPage });

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor.Setup(x => x.ProcessAsync(It.IsAny<IQuery<IMessageReadModel?>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(storedMsg.Object);

        var msgAppService = new Mock<IMessageAppService>();
        msgAppService.Setup(x => x.ProcessMessageEntitiesAsync(It.IsAny<string>(), It.IsAny<IList<IMessageEntity>?>(), It.IsAny<Peer>()))
            .ReturnsAsync(new MessageEntityProcessingResult(null, null));
        msgAppService.Setup(x => x.GetHashtags(It.IsAny<string>())).Returns([]);

        var scraper = new Mock<IWebPageScraperService>();
        scraper.Setup(x => x.ExtractFirstUrl($"See {CustomDomain}/newchan", It.IsAny<IList<IMessageEntity>?>()))
            .Returns($"{CustomDomain}/newchan");
        scraper.Setup(x => x.GetWebPageAsync($"{CustomDomain}/newchan", 0, CallerUserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(newPage);

        var handler = new EditMessageHandler(
            Mock.Of<IMediaHelper>(),
            commandBus.Object,
            new PeerHelper(),
            msgAppService.Object,
            Mock.Of<IDataEncryptionHelper>(),
            Mock.Of<IChannelAdminRightsChecker>(),
            MonitorOf(new MyTelegramMessengerServerOptions()),
            queryProcessor.Object,
            mongo.Database,
            Mock.Of<IObjectMessageSender>(),
            Mock.Of<IMessageConverterService>(),
            Mock.Of<IScheduledMessageStore>(),
            Mock.Of<IScheduledMessageDispatcher>(),
            Mock.Of<IGeoProximityAlertService>(),
            Mock.Of<IUserAppService>(),
            Mock.Of<IMessageEncryptionHelper>(),
            Mock.Of<IPremiumLimitGuard>(),
            Mock.Of<IUrlAuthService>(),
            Mock.Of<IPaidMediaService>(),
            channelAppService: null,
            appConfigHelper: null,
            webPageScraperService: scraper.Object);

        // 1. NoWebpage = true clears existing TMessageMediaWebPage -> TMessageMediaEmpty
        await handler.HandleAsync(CreateRequestInput(), new RequestEditMessage
        {
            Peer = new TInputPeerUser { UserId = 2002 },
            Id = 10,
            Message = $"{CustomDomain}/old",
            NoWebpage = true
        });
        published.Count.ShouldBe(1);
        published[0].Media.ShouldBeOfType<TMessageMediaEmpty>();

        // 2. Editing text with a new link refreshes TMessageMediaWebPage
        await handler.HandleAsync(CreateRequestInput(), new RequestEditMessage
        {
            Peer = new TInputPeerUser { UserId = 2002 },
            Id = 10,
            Message = $"See {CustomDomain}/newchan",
            NoWebpage = false
        });
        published.Count.ShouldBe(2);
        published[1].Media.ShouldBeOfType<TMessageMediaWebPage>().Webpage.ShouldBeSameAs(newPage);
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
