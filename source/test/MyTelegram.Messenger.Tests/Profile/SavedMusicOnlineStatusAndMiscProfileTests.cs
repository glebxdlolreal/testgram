using System.Reflection;
using EventFlow;
using EventFlow.Commands;
using EventFlow.Queries;
using MongoDB.Driver;
using Moq;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Account;
using MyTelegram.Messenger.Handlers.LatestLayer.Contacts;
using MyTelegram.Messenger.Handlers.LatestLayer.Users;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Documents;
using MyTelegram.Messenger.Services.Fragment;
using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Privacy;
using MyTelegram.Messenger.Services.Profile;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Account;
using MyTelegram.Schema.Contacts;
using MyTelegram.Schema.Users;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Profile;

public class SavedMusicOnlineStatusAndMiscProfileTests
{
    private const long SelfId = 5001;

    [Fact]
    public void SavedMusicService_ComputeUpdatedOrder_handles_add_reorder_after_id_unsave_and_cap()
    {
        // Add to top
        var r1 = SavedMusicService.ComputeUpdatedOrder([10L, 20L, 30L], 40L, null, unsave: false);
        r1.Succeeded.ShouldBeTrue();
        r1.UpdatedIds.ShouldBe(new[] { 40L, 10L, 20L, 30L });

        // Re-adding existing moves to top without duplicating
        var r2 = SavedMusicService.ComputeUpdatedOrder([10L, 20L, 30L], 30L, null, unsave: false);
        r2.Succeeded.ShouldBeTrue();
        r2.UpdatedIds.ShouldBe(new[] { 30L, 10L, 20L });

        // Reorder existing after_id
        var r3 = SavedMusicService.ComputeUpdatedOrder([10L, 20L, 30L], 30L, 10L, unsave: false);
        r3.Succeeded.ShouldBeTrue();
        r3.UpdatedIds.ShouldBe(new[] { 10L, 30L, 20L });

        // Missing after_id returns false and preserves list
        var r4 = SavedMusicService.ComputeUpdatedOrder([10L, 20L], 30L, 999L, unsave: false);
        r4.Succeeded.ShouldBeFalse();
        r4.UpdatedIds.ShouldBe(new[] { 10L, 20L });

        // after_id == id while present is no-op returning true
        var r5 = SavedMusicService.ComputeUpdatedOrder([10L, 20L], 10L, 10L, unsave: false);
        r5.Succeeded.ShouldBeTrue();
        r5.UpdatedIds.ShouldBe(new[] { 10L, 20L });

        // Unsave removes cleanly
        var r6 = SavedMusicService.ComputeUpdatedOrder([10L, 20L, 30L], 20L, null, unsave: true);
        r6.Succeeded.ShouldBeTrue();
        r6.UpdatedIds.ShouldBe(new[] { 10L, 30L });

        // Enforces max cap (100)
        var initial100 = Enumerable.Range(1, 100).Select(i => (long)i).ToList();
        var r7 = SavedMusicService.ComputeUpdatedOrder(initial100, 999L, null, unsave: false, maxCount: 100);
        r7.Succeeded.ShouldBeTrue();
        r7.UpdatedIds.Count.ShouldBe(100);
        r7.UpdatedIds[0].ShouldBe(999L);
        r7.UpdatedIds[^1].ShouldBe(99L);
    }

    [Fact]
    public void SavedMusicService_IsValidMusicDocument_distinguishes_music_from_voice_and_video()
    {
        var music = new TDocument
        {
            Id = 1,
            MimeType = "audio/mpeg",
            Attributes = new TVector<IDocumentAttribute>(new TDocumentAttributeAudio { Voice = false, Duration = 180 })
        };
        var voice = new TDocument
        {
            Id = 2,
            MimeType = "audio/ogg",
            Attributes = new TVector<IDocumentAttribute>(new TDocumentAttributeAudio { Voice = true, Duration = 5 })
        };
        var video = new TDocument
        {
            Id = 3,
            MimeType = "video/mp4",
            Attributes = new TVector<IDocumentAttribute>(new TDocumentAttributeVideo { Duration = 10, W = 100, H = 100 })
        };

        SavedMusicService.IsValidMusicDocument(music).ShouldBeTrue();
        SavedMusicService.IsValidMusicDocument(voice).ShouldBeFalse();
        SavedMusicService.IsValidMusicDocument(video).ShouldBeFalse();
    }

    [Fact]
    public async Task GetSavedMusicIds_and_GetSavedMusic_support_not_modified_hashes()
    {
        var savedMusicService = new Mock<ISavedMusicService>();
        savedMusicService.Setup(s => s.GetIdsSortedAsync(SelfId)).ReturnsAsync([100L, 200L]);

        var idsHandler = new GetSavedMusicIdsHandler(savedMusicService.Object);
        var idsRes = (TSavedMusicIds)(await InvokeAsync(idsHandler, SelfId, new RequestGetSavedMusicIds { Hash = 0 }))!;
        idsRes.Ids.ShouldBe(new[] { 100L, 200L });

        var expectedIdsHash = VectorHashHelper.ComputeHash([100L, 200L]);
        var idsNotMod = await InvokeAsync(idsHandler, SelfId, new RequestGetSavedMusicIds { Hash = expectedIdsHash });
        idsNotMod.ShouldBeOfType<TSavedMusicIdsNotModified>();

        var doc1 = new TDocument { Id = 200L, AccessHash = 1, FileReference = ReadOnlyMemory<byte>.Empty, MimeType = "audio/mpeg", Attributes = [], Thumbs = [], VideoThumbs = [], DcId = 2 };
        var doc2 = new TDocument { Id = 100L, AccessHash = 2, FileReference = ReadOnlyMemory<byte>.Empty, MimeType = "audio/mpeg", Attributes = [], Thumbs = [], VideoThumbs = [], DcId = 2 };
        savedMusicService.Setup(s => s.GetPageAsync(SelfId, 0, 20))
            .ReturnsAsync(new SavedMusicPageResult(2, [doc1, doc2]));

        var peerHelper = new Mock<IPeerHelper>();
        peerHelper.Setup(p => p.GetPeer(It.IsAny<IInputUser>(), SelfId)).Returns(new Peer(PeerType.User, SelfId));
        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(u => u.GetAsync(SelfId)).ReturnsAsync(Mock.Of<IUserReadModel>());

        var pageHandler = new GetSavedMusicHandler(
            peerHelper.Object,
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>(),
            userAppService.Object,
            Mock.Of<IPrivacyAppService>(),
            savedMusicService.Object);

        var pageRes = (TSavedMusic)(await InvokeAsync(pageHandler, SelfId, new RequestGetSavedMusic
        {
            Id = new TInputUserSelf(),
            Offset = 0,
            Limit = 20,
            Hash = 0
        }))!;
        pageRes.Count.ShouldBe(2);
        pageRes.Documents.Select(d => d.Id).ShouldBe(new[] { 200L, 100L });

        var pageHash = VectorHashHelper.ComputeHash([200L, 100L]);
        var pageNotMod = (TSavedMusicNotModified)(await InvokeAsync(pageHandler, SelfId, new RequestGetSavedMusic
        {
            Id = new TInputUserSelf(),
            Offset = 0,
            Limit = 20,
            Hash = pageHash
        }))!;
        pageNotMod.Count.ShouldBe(2);
    }

    [Fact]
    public void UserStatus_offline_and_PrivacyMaskingHelper_buckets_with_by_me()
    {
        var userStatus = new UserStatus(SelfId, true);
        userStatus.SetLastOnline(DateTime.UtcNow.AddMinutes(-10));
        userStatus.UpdateStatus(online: false);
        userStatus.Online.ShouldBeFalse();
        (DateTime.UtcNow - userStatus.LastUpdateDate).TotalSeconds.ShouldBeLessThan(5);

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var recent = PrivacyMaskingHelper.MaskStatusTimestamp(new TUserStatusOffline { WasOnline = now - 3600 }, byMe: true)
            .ShouldBeOfType<TUserStatusRecently>();
        recent.ByMe.ShouldBeTrue();

        var lastWeek = PrivacyMaskingHelper.MaskStatusTimestamp(new TUserStatusOffline { WasOnline = now - 5 * 86400 }, byMe: true)
            .ShouldBeOfType<TUserStatusLastWeek>();
        lastWeek.ByMe.ShouldBeTrue();

        var lastMonth = PrivacyMaskingHelper.MaskStatusTimestamp(new TUserStatusOffline { WasOnline = now - 15 * 86400 }, byMe: false)
            .ShouldBeOfType<TUserStatusLastMonth>();
        lastMonth.ByMe.ShouldBeFalse();

        PrivacyMaskingHelper.MaskStatusTimestamp(new TUserStatusOffline { WasOnline = now - 45 * 86400 }, byMe: true)
            .ShouldBeOfType<TUserStatusEmpty>();
    }

    [Fact]
    public async Task CheckUsername_and_ResolveUsername_validate_format_and_strip_at_sign()
    {
        var checkHandler = new CheckUsernameHandler(
            Mock.Of<IQueryProcessor>(),
            Mock.Of<IUsernameHelper>(),
            Mock.Of<IFragmentCollectibleCatalog>());
        var exEmpty = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(checkHandler, SelfId, new RequestCheckUsername { Username = "" }));
        exEmpty.RpcError.Message.ShouldBe("USERNAME_INVALID");

        var usernameHelper = new Mock<IUsernameHelper>();
        usernameHelper.Setup(h => h.IsValidUsername("bad!")).Returns(false);
        usernameHelper.Setup(h => h.IsValidUsername("nobody_here")).Returns(true);

        var resolveHandler = new ResolveUsernameHandler(
            Mock.Of<IQueryProcessor>(),
            Mock.Of<IChatConverterService>(),
            Mock.Of<IUserConverterService>(),
            Mock.Of<IUserAppService>(),
            Mock.Of<IChannelAppService>(),
            Mock.Of<IPhotoAppService>(),
            usernameHelper.Object,
            Mock.Of<IMongoDatabase>());

        var exInvalid = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(resolveHandler, SelfId, new RequestResolveUsername { Username = "@bad!" }));
        exInvalid.RpcError.Message.ShouldBe("USERNAME_INVALID");

        var exNotOccupied = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(resolveHandler, SelfId, new RequestResolveUsername { Username = "@Nobody_Here" }));
        exNotOccupied.RpcError.Message.ShouldBe("USERNAME_NOT_OCCUPIED");
    }

    [Fact]
    public async Task UpdateColor_allows_clearing_without_premium_and_validates_background_emoji()
    {
        var nonPremiumUser = new Mock<IUserReadModel>();
        nonPremiumUser.SetupGet(u => u.UserId).Returns(SelfId);
        nonPremiumUser.SetupGet(u => u.Premium).Returns(false);
        var userAppService = new Mock<IUserAppService>();
        userAppService.Setup(u => u.GetAsync(SelfId)).ReturnsAsync(nonPremiumUser.Object);

        var commandBus = new Mock<ICommandBus>();
        var docReader = new Mock<IDocumentReader>();

        var handler = new UpdateColorHandler(
            commandBus.Object,
            userAppService.Object,
            new PeerColorPaletteProvider(),
            docReader.Object,
            Mock.Of<IMongoDatabase>());

        // Non-premium user can clear color (color = null)
        var cleared = await InvokeAsync(handler, SelfId, new RequestUpdateColor { Color = null });
        cleared.ShouldBeOfType<TBoolTrue>();

        // Premium user with non-existent BackgroundEmojiId gets DOCUMENT_INVALID
        nonPremiumUser.SetupGet(u => u.Premium).Returns(true);
        docReader.Setup(d => d.GetAsync(77777L, It.IsAny<CancellationToken>())).ReturnsAsync((IDocumentReadModel?)null);

        var exDoc = await Should.ThrowAsync<RpcException>(() =>
            InvokeAsync(handler, SelfId, new RequestUpdateColor
            {
                Color = new TPeerColor { Color = 2, BackgroundEmojiId = 77777L }
            }));
        exDoc.RpcError.Message.ShouldBe("DOCUMENT_INVALID");
    }

    [Fact]
    public void AppConfigHelper_and_BotMethodPolicy_match_profile_spec()
    {
        var helper = new AppConfigHelper();
        var cfg = (TJsonObject)helper.GetAppConfig();
        var map = cfg.Value.OfType<TJsonObjectValue>().ToDictionary(v => v.Key, v => v.Value);

        map["contact_note_length_limit"].ShouldBeOfType<TJsonNumber>().Value.ShouldBe(128);
        map["stars_rating_learnmore_url"].ShouldBeOfType<TJsonString>().Value
            .ShouldBe("https://telegram.org/faq#q-what-does-profile-rating-mean");

        var botId = MyTelegramConsts.BotUserInitId + 1;
        BotMethodPolicy.IsForbiddenForBot(botId, new RequestUpdateProfile()).ShouldBeTrue();
        BotMethodPolicy.IsForbiddenForBot(botId, new RequestUpdateBirthday()).ShouldBeTrue();
        BotMethodPolicy.IsForbiddenForBot(botId, new RequestUpdatePersonalChannel()).ShouldBeTrue();
        BotMethodPolicy.IsForbiddenForBot(botId, new RequestUpdateContactNote()).ShouldBeTrue();
        BotMethodPolicy.IsForbiddenForBot(botId, new RequestSaveMusic()).ShouldBeTrue();
        BotMethodPolicy.IsForbiddenForBot(botId, new RequestGetSavedMusicIds()).ShouldBeTrue();
        BotMethodPolicy.IsForbiddenForBot(botId, new RequestSetMainProfileTab()).ShouldBeTrue();
        BotMethodPolicy.IsForbiddenForBot(botId, new RequestInvokeWithBusinessConnection
        {
            ConnectionId = "conn-1",
            Query = new RequestUpdateProfile { FirstName = "Business" }
        }).ShouldBeFalse();
    }

    private static async Task<object?> InvokeAsync(object handler, long userId, object request)
    {
        var input = new Mock<IRequestInput>(MockBehavior.Loose);
        input.SetupGet(i => i.UserId).Returns(userId);
        var method = handler.GetType().GetMethod("HandleCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(handler, [input.Object, request])!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task);
    }
}
