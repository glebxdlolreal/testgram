using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.Themes;
using MyTelegram.Messenger.Services.WallPapers;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Account;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Themes;

public class ChatThemeServiceTests
{
    private const long UserA = 2_000_001;
    private const long UserB = 2_000_002;
    private const long UserC = 2_000_003;
    private const long ChannelId = 800_000_000_001;

    [RequiresMongoDbFact]
    public async Task GetChatThemes_serves_fallback_and_honors_stable_hash()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var (service, _) = CreateService(mongo.Database);

        var first = (await service.GetChatThemesAsync(UserA, hash: 0)).ShouldBeOfType<TThemes>();
        first.Themes.Count.ShouldBe(10);
        first.Hash.ShouldNotBe(0);

        var firstTheme = first.Themes[0].ShouldBeOfType<TTheme>();
        firstTheme.ForChat.ShouldBeTrue();
        firstTheme.Emoticon.ShouldBe("🏠");
        firstTheme.Settings.ShouldNotBeNull();
        firstTheme.Settings!.Count.ShouldBe(2);
        firstTheme.Settings[0].ShouldBeOfType<TThemeSettings>()
            .Wallpaper.ShouldBeOfType<TWallPaperNoFile>()
            .Settings.ShouldBeOfType<TWallPaperSettings>()
            .Emoticon.ShouldBe("🏠");

        var second = await service.GetChatThemesAsync(UserA, hash: first.Hash);
        second.ShouldBeOfType<TThemesNotModified>();
    }

    [RequiresMongoDbFact]
    public async Task GetUniqueGiftChatThemes_returns_empty_list_never_NotModified_when_none_owned()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var (service, _) = CreateService(mongo.Database);

        var result = (await service.GetUniqueGiftChatThemesAsync(MakeInput(UserA), "", 50, 0))
            .ShouldBeOfType<TChatThemes>();
        result.Themes.Count.ShouldBe(0);
        result.Hash.ShouldBe(0);
        result.NextOffset.ShouldBeNull();
    }

    [RequiresMongoDbFact]
    public async Task GetUniqueGiftChatThemes_paginates_builds_full_StarGiftUnique_and_honors_hash()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var (service, _) = CreateService(mongo.Database);

        await SeedGiftTypeAsync(mongo.Database, giftId: 900, themeAvailable: true);
        await SeedUniqueGiftAsync(mongo.Database, uniqueId: 1, giftId: 900, slug: "Crystal-1", ownerId: UserA, date: 100);
        await SeedUniqueGiftAsync(mongo.Database, uniqueId: 2, giftId: 900, slug: "Crystal-2", ownerId: UserA, date: 200,
            themePeerType: (int)PeerType.User, themePeerId: UserB);
        await SeedUniqueGiftAsync(mongo.Database, uniqueId: 3, giftId: 900, slug: "Crystal-3", ownerId: UserA, date: 300,
            burned: true);

        // Page 1 (limit 1) -> returns newest non-burned gift (Crystal-2) with NextOffset="1" and ThemePeer=UserB.
        var page1 = (await service.GetUniqueGiftChatThemesAsync(MakeInput(UserA), "", 1, 0))
            .ShouldBeOfType<TChatThemes>();
        page1.Themes.Count.ShouldBe(1);
        page1.NextOffset.ShouldBe("1");
        page1.Hash.ShouldNotBe(0);

        var giftTheme1 = page1.Themes[0].ShouldBeOfType<TChatThemeUniqueGift>();
        var gift1 = giftTheme1.Gift.ShouldBeOfType<TStarGiftUnique>();
        gift1.Slug.ShouldBe("Crystal-2");
        gift1.ThemeAvailable.ShouldBeTrue();
        gift1.ThemePeer.ShouldBeOfType<TPeerUser>().UserId.ShouldBe(UserB);
        gift1.Attributes.Count.ShouldBeGreaterThanOrEqualTo(3);
        giftTheme1.ThemeSettings.Count.ShouldBe(2);

        // Page 2 -> returns Crystal-1 with NextOffset=null.
        var page2 = (await service.GetUniqueGiftChatThemesAsync(MakeInput(UserA), "1", 1, 0))
            .ShouldBeOfType<TChatThemes>();
        page2.Themes.Count.ShouldBe(1);
        page2.NextOffset.ShouldBeNull();
        page2.Themes[0].ShouldBeOfType<TChatThemeUniqueGift>().Gift.ShouldBeOfType<TStarGiftUnique>().Slug.ShouldBe("Crystal-1");

        // Requoting page 1 hash returns NotModified.
        var requote = await service.GetUniqueGiftChatThemesAsync(MakeInput(UserA), "", 50, page1.Hash);
        requote.ShouldBeOfType<TChatThemesNotModified>();
    }

    [RequiresMongoDbFact]
    public async Task SetChatTheme_private_chat_is_symmetric_validates_emoji_and_enforces_EMOJI_NOT_MODIFIED()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var (service, sentMessages) = CreateService(mongo.Database);
        var peerB = new TInputPeerUser { UserId = UserB, AccessHash = 1 };

        // Invalid emoji rejected with EMOJI_INVALID.
        var badEmoji = await Should.ThrowAsync<RpcException>(() =>
            service.SetChatThemeAsync(MakeInput(UserA), peerB, new TInputChatTheme { Emoticon = "not_a_theme" }));
        badEmoji.RpcError.Message.ShouldBe("EMOJI_INVALID");

        // Clearing when already empty returns EMOJI_NOT_MODIFIED.
        var alreadyEmpty = await Should.ThrowAsync<RpcException>(() =>
            service.SetChatThemeAsync(MakeInput(UserA), peerB, new TInputChatThemeEmpty()));
        alreadyEmpty.RpcError.Message.ShouldBe("EMOJI_NOT_MODIFIED");

        // User A sets 🏠 -> both User A and User B see it via GetUserChatThemeAsync!
        var setInput = MakeInput(UserA);
        var rpcResult = await service.SetChatThemeAsync(setInput, peerB, new TInputChatTheme { Emoticon = "🏠" });
        rpcResult.ShouldBeNull();

        (await service.GetUserChatThemeAsync(UserA, UserB)).ShouldBeOfType<TChatTheme>().Emoticon.ShouldBe("🏠");
        (await service.GetUserChatThemeAsync(UserB, UserA)).ShouldBeOfType<TChatTheme>().Emoticon.ShouldBe("🏠");
        sentMessages.Count.ShouldBe(1);
        sentMessages[0].RequestInfo.ReqMsgId.ShouldBe(setInput.ReqMsgId);
        sentMessages[0].MessageAction.ShouldBeOfType<TMessageActionSetChatTheme>()
            .Theme.ShouldBeOfType<TChatTheme>().Emoticon.ShouldBe("🏠");

        // Must never write directly to eventflow-dialogreadmodel.
        (await mongo.Database.GetCollection<BsonDocument>("eventflow-dialogreadmodel")
            .CountDocumentsAsync(Builders<BsonDocument>.Filter.Empty)).ShouldBe(0);

        // Repeating the same theme throws EMOJI_NOT_MODIFIED.
        var repeat = await Should.ThrowAsync<RpcException>(() =>
            service.SetChatThemeAsync(MakeInput(UserB), new TInputPeerUser { UserId = UserA, AccessHash = 1 },
                new TInputChatTheme { Emoticon = "🏠" }));
        repeat.RpcError.Message.ShouldBe("EMOJI_NOT_MODIFIED");

        // User B clears theme -> cleared for both A and B.
        await service.SetChatThemeAsync(MakeInput(UserB), new TInputPeerUser { UserId = UserA, AccessHash = 1 },
            new TInputChatThemeEmpty());
        (await service.GetUserChatThemeAsync(UserA, UserB)).ShouldBeNull();
        (await service.GetUserChatThemeAsync(UserB, UserA)).ShouldBeNull();
    }

    [RequiresMongoDbFact]
    public async Task SetChatTheme_saved_messages_works_with_PeerType_Self()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var (service, _) = CreateService(mongo.Database);

        await service.SetChatThemeAsync(MakeInput(UserA), new TInputPeerSelf(), new TInputChatTheme { Emoticon = "🌙" });

        (await service.GetUserChatThemeAsync(UserA, UserA)).ShouldBeOfType<TChatTheme>().Emoticon.ShouldBe("🌙");
    }

    [RequiresMongoDbFact]
    public async Task SetChatTheme_channel_forbids_gift_themes_requires_admin_and_reads_ThemeEmoticon()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var (service, _, adminCheckerMock) = CreateServiceWithMocks(mongo.Database);
        var channelPeer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 1 };

        // Non-admin rejected with CHAT_ADMIN_REQUIRED.
        adminCheckerMock.Setup(c => c.CheckAdminRightAsync(ChannelId, UserB, It.IsAny<Func<ChatAdminRights, bool>>(), It.IsAny<RpcError?>()))
            .Returns(() => Task.FromException(new RpcException(RpcErrors.RpcErrors403.ChatAdminRequired)));

        var notAdmin = await Should.ThrowAsync<RpcException>(() =>
            service.SetChatThemeAsync(MakeInput(UserB), channelPeer, new TInputChatTheme { Emoticon = "🔥" }));
        notAdmin.RpcError.Message.ShouldBe("CHAT_ADMIN_REQUIRED");

        // Gift themes forbidden on channels.
        var giftOnChannel = await Should.ThrowAsync<RpcException>(() =>
            service.SetChatThemeAsync(MakeInput(UserA), channelPeer, new TInputChatThemeUniqueGift { Slug = "Crystal-1" }));
        giftOnChannel.RpcError.Message.ShouldBe("THEME_INVALID");

        // Admin sets emoji theme -> GetChannelThemeEmoticonAsync returns it.
        await service.SetChatThemeAsync(MakeInput(UserA), channelPeer, new TInputChatTheme { Emoticon = "🔥" });
        (await service.GetChannelThemeEmoticonAsync(ChannelId)).ShouldBe("🔥");
    }

    [RequiresMongoDbFact]
    public async Task SetChatTheme_gift_theme_moves_exclusively_between_chats_and_clears_on_transfer()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var (service, sentMessages) = CreateService(mongo.Database);

        await SeedGiftTypeAsync(mongo.Database, giftId: 901, themeAvailable: true);
        await SeedUniqueGiftAsync(mongo.Database, uniqueId: 10, giftId: 901, slug: "Ruby-10", ownerId: UserA, date: 500);

        var peerB = new TInputPeerUser { UserId = UserB, AccessHash = 1 };
        var peerC = new TInputPeerUser { UserId = UserC, AccessHash = 1 };

        // User B does not own Ruby-10 -> rejected.
        var notOwner = await Should.ThrowAsync<RpcException>(() =>
            service.SetChatThemeAsync(MakeInput(UserB), new TInputPeerUser { UserId = UserA, AccessHash = 1 },
                new TInputChatThemeUniqueGift { Slug = "Ruby-10" }));
        notOwner.RpcError.Message.ShouldBe("THEME_INVALID");

        // User A applies Ruby-10 to chat with User B.
        await service.SetChatThemeAsync(MakeInput(UserA), peerB, new TInputChatThemeUniqueGift { Slug = "Ruby-10" });

        var themeAB = (await service.GetUserChatThemeAsync(UserB, UserA)).ShouldBeOfType<TChatThemeUniqueGift>();
        var giftAB = themeAB.Gift.ShouldBeOfType<TStarGiftUnique>();
        giftAB.Slug.ShouldBe("Ruby-10");
        giftAB.ThemePeer.ShouldBeOfType<TPeerUser>().UserId.ShouldBe(UserB);
        giftAB.Attributes.Count.ShouldBeGreaterThanOrEqualTo(3);
        sentMessages[^1].MessageAction.ShouldBeOfType<TMessageActionSetChatTheme>()
            .Theme.ShouldBeOfType<TChatThemeUniqueGift>().Gift.ShouldBeOfType<TStarGiftUnique>()
            .Attributes.Count.ShouldBeGreaterThanOrEqualTo(3);

        // User A moves Ruby-10 to chat with User C -> automatically removed from A<->B, theme_peer now UserC.
        await service.SetChatThemeAsync(MakeInput(UserA), peerC, new TInputChatThemeUniqueGift { Slug = "Ruby-10" });

        (await service.GetUserChatThemeAsync(UserA, UserB)).ShouldBeNull();
        (await service.GetUserChatThemeAsync(UserB, UserA)).ShouldBeNull();
        var themeAC = (await service.GetUserChatThemeAsync(UserA, UserC)).ShouldBeOfType<TChatThemeUniqueGift>();
        themeAC.Gift.ShouldBeOfType<TStarGiftUnique>().ThemePeer.ShouldBeOfType<TPeerUser>().UserId.ShouldBe(UserC);

        // Simulating transfer/burn clears both theme_peer and chat A<->C.
        await service.ClearGiftThemeForGiftAsync("Ruby-10");
        (await service.GetUserChatThemeAsync(UserA, UserC)).ShouldBeNull();
        var updatedUnique = await mongo.Database.GetCollection<UniqueStarGiftDocument>("unique-star-gifts")
            .Find(d => d.Slug == "Ruby-10").FirstOrDefaultAsync();
        updatedUnique!.ThemePeerId.ShouldBeNull();
    }

    private static (ChatThemeService Service, List<SendMessageInput> SentMessages) CreateService(IMongoDatabase db)
    {
        var (service, sent, _) = CreateServiceWithMocks(db);
        return (service, sent);
    }

    private static (ChatThemeService Service, List<SendMessageInput> SentMessages, Mock<IChannelAdminRightsChecker> AdminChecker)
        CreateServiceWithMocks(IMongoDatabase db)
    {
        var fileRefMock = new Mock<IFileReferenceHelper>();
        fileRefMock.Setup(f => f.Create(It.IsAny<AccessHashType>(), It.IsAny<long>())).Returns([1, 2, 3, 4]);
        var wpCatalog = new WallPaperCatalog(db, fileRefMock.Object, NullLogger<WallPaperCatalog>.Instance);

        var sentMessages = new List<SendMessageInput>();
        var messageAppMock = new Mock<IMessageAppService>();
        messageAppMock.Setup(m => m.SendMessageAsync(It.IsAny<List<SendMessageInput>>()))
            .Callback<List<SendMessageInput>>(list => sentMessages.AddRange(list))
            .Returns(Task.CompletedTask);

        var peerHelperMock = new Mock<IPeerHelper>();
        peerHelperMock.Setup(p => p.GetPeer(It.IsAny<IInputPeer>(), It.IsAny<long>()))
            .Returns((IInputPeer ip, long self) => ip switch
            {
                TInputPeerSelf => new Peer(PeerType.Self, self),
                TInputPeerUser u => u.UserId == self ? new Peer(PeerType.Self, self) : new Peer(PeerType.User, u.UserId),
                TInputPeerChannel c => new Peer(PeerType.Channel, c.ChannelId),
                _ => new Peer(PeerType.Empty, 0)
            });

        var accessMock = new Mock<IAccessHashHelper2>();
        accessMock.Setup(a => a.CheckAccessHashAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputPeer>()))
            .Returns(Task.CompletedTask);

        var userAppMock = new Mock<IUserAppService>();
        userAppMock.Setup(u => u.GetAsync(It.IsAny<long>()))
            .ReturnsAsync((long uid) => Mock.Of<IUserReadModel>(x => x.UserId == uid));

        var channelAppMock = new Mock<IChannelAppService>();
        channelAppMock.Setup(c => c.GetAsync(It.IsAny<long?>()))
            .ReturnsAsync((long? cid) => cid.HasValue ? Mock.Of<IChannelReadModel>(x => x.ChannelId == cid.Value) : null);

        var adminCheckerMock = new Mock<IChannelAdminRightsChecker>();
        adminCheckerMock.Setup(c => c.CheckAdminRightAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<Func<ChatAdminRights, bool>>(), It.IsAny<RpcError?>()))
            .Returns(Task.CompletedTask);

        var userConvMock = new Mock<IUserConverterService>();
        userConvMock.Setup(c => c.GetUserListAsync(It.IsAny<IRequestInput>(), It.IsAny<List<long>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<int>()))
            .ReturnsAsync((IRequestInput _, List<long> ids, bool _, bool _, int _) =>
                ids.Select(id => (ILayeredUser)new TUser { Id = id, FirstName = $"U{id}" }).ToList());

        var chatConvMock = new Mock<IChatConverterService>();
        chatConvMock.Setup(c => c.GetChannelListAsync(It.IsAny<IRequestInput>(), It.IsAny<List<long>>(),
                It.IsAny<IReadOnlyCollection<IChannelMemberReadModel>?>(), It.IsAny<int>()))
            .ReturnsAsync([]);

        var service = new ChatThemeService(
            db,
            wpCatalog,
            messageAppMock.Object,
            peerHelperMock.Object,
            accessMock.Object,
            userAppMock.Object,
            channelAppMock.Object,
            adminCheckerMock.Object,
            userConvMock.Object,
            chatConvMock.Object,
            NullLogger<ChatThemeService>.Instance);

        return (service, sentMessages, adminCheckerMock);
    }

    private static IRequestInput MakeInput(long userId)
    {
        var mock = new Mock<IRequestInput>();
        mock.SetupGet(x => x.UserId).Returns(userId);
        mock.SetupGet(x => x.Layer).Returns(222);
        mock.SetupGet(x => x.AuthKeyId).Returns(100);
        mock.SetupGet(x => x.PermAuthKeyId).Returns(200);
        mock.SetupGet(x => x.RequestId).Returns(Guid.NewGuid());
        return mock.Object;
    }

    private static Task SeedGiftTypeAsync(IMongoDatabase db, long giftId, bool themeAvailable)
    {
        return db.GetCollection<StarGiftDocument>("star-gifts").InsertOneAsync(new StarGiftDocument
        {
            Id = ObjectId.GenerateNewId(),
            GiftId = giftId,
            Title = "Crystal",
            Stars = 100,
            ConvertStars = 85,
            ThemeAvailable = themeAvailable
        });
    }

    private static Task SeedUniqueGiftAsync(
        IMongoDatabase db,
        long uniqueId,
        long giftId,
        string slug,
        long ownerId,
        int date,
        bool burned = false,
        int? themePeerType = null,
        long? themePeerId = null)
    {
        return db.GetCollection<UniqueStarGiftDocument>("unique-star-gifts").InsertOneAsync(new UniqueStarGiftDocument
        {
            Id = ObjectId.GenerateNewId(),
            UniqueId = uniqueId,
            GiftId = giftId,
            Title = "Crystal",
            Slug = slug,
            Num = (int)uniqueId,
            OwnerUserId = ownerId,
            FromUserId = ownerId,
            OriginalRecipientUserId = ownerId,
            Date = date,
            AvailabilityIssued = 10,
            AvailabilityTotal = 100,
            Burned = burned,
            ThemeAvailable = true,
            ThemePeerType = themePeerType,
            ThemePeerId = themePeerId,
            Attributes =
            [
                new UniqueGiftAttribute { Type = "model", Name = "Diamond", DocumentId = 1001, DocumentAccessHash = 1002, RarityPermille = 50 },
                new UniqueGiftAttribute { Type = "pattern", Name = "Star", DocumentId = 1003, DocumentAccessHash = 1004, RarityPermille = 50 },
                new UniqueGiftAttribute { Type = "backdrop", Name = "Ocean", BackdropId = 1, CenterColor = 0x3390EC, EdgeColor = 0x1A5276, PatternColor = 0x55AAFF, TextColor = 0xFFFFFF, RarityPermille = 50 }
            ]
        });
    }
}
