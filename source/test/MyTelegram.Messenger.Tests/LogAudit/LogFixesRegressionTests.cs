using System.Security.Cryptography;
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
using MyTelegram.Abstractions;
using MyTelegram.Core;
using MyTelegram.Converters.TLObjects.Interfaces;
using MyTelegram.Domain.Aggregates.Dialog;
using MyTelegram.Domain.Shared;
using MyTelegram.EventBus;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Auth;
using MyTelegram.Messenger.Handlers.LatestLayer.Channels;
using MyTelegram.Messenger.Handlers.LatestLayer.Feed;
using MyTelegram.Messenger.Handlers.LatestLayer.Langpack;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Handlers.LatestLayer.Stories;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Documents;
using MyTelegram.Messenger.Services.Entities;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Stats.Ingestion;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Auth;
using MyTelegram.Schema.Channels;
using MyTelegram.Schema.Extensions;
using MyTelegram.Schema.Feed;
using MyTelegram.Schema.Langpack;
using MyTelegram.Schema.Messages;
using MyTelegram.Schema.Payments;
using MyTelegram.Schema.Stories;
using MyTelegram.Services.Services;
using MyTelegram.Services.TLObjectConverters;
using Shouldly;
using ChannelReadHistoryHandler = MyTelegram.Messenger.Handlers.LatestLayer.Channels.ReadHistoryHandler;
using LangpackGetDifferenceHandler = MyTelegram.Messenger.Handlers.LatestLayer.Langpack.GetDifferenceHandler;

namespace MyTelegram.Messenger.Tests.LogAudit;

public class LogFixesRegressionTests
{
    [Fact]
    public void StoryMusicPreservesAudioMetadataAndAlbums()
    {
        var music = new TDocument
        {
            Id = 73, AccessHash = 55, DcId = 4, Size = 123456, MimeType = "audio/ogg",
            Attributes = [new TDocumentAttributeAudio { Duration = 61, Title = "Track" }]
        };
        var story = new StoryDocument
        {
            MediaType = StoryHelper.MediaTypePhoto, MediaFileId = 91, OwnerPeerId = 42,
            MusicDocumentId = music.Id, MusicDocument = music.ToBytes(), AlbumIds = [3, 7]
        };
        var item = StoryHelper.ConvertToStoryItem(Mock.Of<IFileReferenceHelper>(), story).ShouldBeOfType<TStoryItem>();
        var audio = item.Music.ShouldBeOfType<TDocument>();
        audio.Size.ShouldBe(123456);
        audio.MimeType.ShouldBe("audio/ogg");
        audio.Attributes.Single().ShouldBeOfType<TDocumentAttributeAudio>().Duration.ShouldBe(61);
        item.Albums!.ToArray().ShouldBe(new[] { 3, 7 });
    }

    private const long UserId = 1_474_613_449L;
    private const long ChannelId = 800_000_090_337L;
    private const long PermAuthKeyId = -8_492_515_062_238_551_677L;
    private const long GenericTempKeyId = 2_882_534_114_763_091_841L;
    private const long MediaTempKeyId = -4_543_518_193_088_769_712L;
    private const long ExportedAccessHashKeyId = 1_691_150_193_332_985_132L;

    private static IRequestInput CreateInput(
        long userId = UserId,
        long authKeyId = GenericTempKeyId,
        long permAuthKeyId = PermAuthKeyId,
        long accessHashKeyId = ExportedAccessHashKeyId,
        DeviceType deviceType = DeviceType.Android)
    {
        var input = new Mock<IRequestInput>();
        input.SetupGet(x => x.UserId).Returns(userId);
        input.SetupGet(x => x.AuthKeyId).Returns(authKeyId);
        input.SetupGet(x => x.PermAuthKeyId).Returns(permAuthKeyId);
        input.SetupGet(x => x.AccessHashKeyId).Returns(accessHashKeyId);
        input.SetupGet(x => x.ReqMsgId).Returns(1001L);
        input.SetupGet(x => x.Layer).Returns(Layers.LayerLatest);
        input.SetupGet(x => x.DeviceType).Returns(deviceType);
        return input.Object;
    }

    private static T Unwrap<T>(IObject? result) where T : class =>
        result is TRpcResult rpc ? (T)rpc.Result : (T)result!;

    private static IAsyncCursor<BsonDocument> CreateCursor(IEnumerable<BsonDocument> docs)
    {
        var list = docs.ToList();
        var cursor = new Mock<IAsyncCursor<BsonDocument>>();
        var first = true;
        cursor.SetupGet(x => x.Current).Returns(() => list);
        cursor.Setup(x => x.MoveNextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (!first || list.Count == 0)
                {
                    return false;
                }

                first = false;
                return true;
            });
        cursor.Setup(x => x.MoveNext(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (!first || list.Count == 0)
                {
                    return false;
                }

                first = false;
                return true;
            });
        return cursor.Object;
    }

    private static Mock<IMongoCollection<BsonDocument>> MockCollection(Func<List<BsonDocument>> readDocs)
    {
        var col = new Mock<IMongoCollection<BsonDocument>>();
        col.Setup(x => x.FindAsync(
                It.IsAny<FilterDefinition<BsonDocument>>(),
                It.IsAny<FindOptions<BsonDocument, BsonDocument>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => CreateCursor(readDocs()));
        return col;
    }

    // ------------------------------------------------------------------
    // 1. MediaHelper & StoryMediaService UserId propagation
    // ------------------------------------------------------------------

    [Fact]
    public void MediaHelper_BuildSaveMediaRequest_sets_UserId_and_serializes_media()
    {
        var media = new TInputMediaUploadedPhoto
        {
            File = new TInputFile { Id = 123456L, Parts = 2, Name = "photo.jpg", Md5Checksum = string.Empty }
        };

        var request = MediaHelper.BuildSaveMediaRequest(media, UserId);

        request.UserId.ShouldBe(UserId);
        request.Media.Length.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task StoryMediaService_propagates_uploaderUserId_to_IMediaHelper()
    {
        long capturedUserId = -1;
        var mediaHelper = new Mock<IMediaHelper>();
        mediaHelper
            .Setup(x => x.SaveMediaAsync(It.IsAny<IInputMedia>(), It.IsAny<long>()))
            .Callback<IInputMedia, long>((_, uid) => capturedUserId = uid)
            .ReturnsAsync(new TMessageMediaPhoto
            {
                Photo = new TPhoto
                {
                    Id = 999L,
                    AccessHash = 777L,
                    FileReference = new byte[] { 1, 2, 3 },
                    Date = 1_700_000_000,
                    DcId = 2,
                    Sizes = [new TPhotoStrippedSize { Type = "i", Bytes = new byte[] { 1, 1, 1 } }]
                }
            });

        var svc = new StoryMediaService(
            mediaHelper.Object,
            new Mock<IMongoDatabase>().Object,
            NullLogger<StoryMediaService>.Instance,
            Mock.Of<MyTelegram.Messenger.Services.VideoProcessing.IStoredFileStorage>(),
            Mock.Of<MyTelegram.Messenger.Services.VideoProcessing.IVideoTranscoder>(),
            Mock.Of<MyTelegram.Messenger.Services.Documents.IDocumentReader>());

        var info = await svc.SaveStoryMediaAsync(
            new TInputMediaUploadedPhoto
            {
                File = new TInputFile { Id = 1L, Parts = 1, Name = "s.jpg", Md5Checksum = string.Empty }
            },
            UserId);

        capturedUserId.ShouldBe(UserId);
        info.FileId.ShouldBe(999L);
    }

    // ------------------------------------------------------------------
    // 2. ImportAuthorizationHandler sibling temp-key AccessHashKeyId sync
    // ------------------------------------------------------------------

    [Fact]
    public async Task ImportAuthorizationHandler_publishes_UserSignInSuccess_first_and_binds_unexpired_sibling_temp_keys()
    {
        var authBytes = RandomNumberGenerator.GetBytes(32);
        var hashHex = BitConverter.ToString(SHA1.HashData(authBytes)).Replace("-", string.Empty);
        var cacheKey = AuthorizationCacheItem.GetCacheKey(hashHex);

        var cache = new Mock<ICacheManager<AuthorizationCacheItem>>();
        cache.Setup(x => x.GetAsync(cacheKey))
            .ReturnsAsync(new AuthorizationCacheItem(UserId, ExportedAccessHashKeyId, DcId: 2));

        var publishedEvents = new List<object>();
        var eventBus = new Mock<IEventBus>();
        eventBus.Setup(x => x.PublishAsync(It.IsAny<UserSignInSuccessEvent>(), It.IsAny<string?>()))
            .Callback<UserSignInSuccessEvent, string?>((e, _) => publishedEvents.Add(e))
            .Returns(Task.CompletedTask);
        eventBus.Setup(x => x.PublishAsync(It.IsAny<BindUserIdToSessionEvent>(), It.IsAny<string?>()))
            .Callback<BindUserIdToSessionEvent, string?>((e, _) => publishedEvents.Add(e))
            .Returns(Task.CompletedTask);

        var userRm = new Mock<IUserReadModel>();
        userRm.SetupGet(x => x.UserId).Returns(UserId);
        var userApp = new Mock<IUserAppService>();
        userApp.Setup(x => x.GetAsync(UserId)).ReturnsAsync(userRm.Object);

        var authConverter = new Mock<IAuthorizationConverter>();
        authConverter.Setup(x => x.CreateAuthorization(It.IsAny<IUser?>(), It.IsAny<bool>()))
            .Returns(new Schema.Auth.TAuthorization());
        var layered = new Mock<ILayeredService<IAuthorizationConverter>>();
        layered.Setup(x => x.GetConverter(It.IsAny<int>())).Returns(authConverter.Object);

        var userConverter = new Mock<IUserConverterService>();
        userConverter.Setup(x => x.ToUser(
                It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<IUserReadModel>(),
                It.IsAny<IReadOnlyCollection<IPhotoReadModel>?>(), It.IsAny<IContactReadModel?>(),
                It.IsAny<IContactReadModel?>(), It.IsAny<IReadOnlyCollection<IPrivacyReadModel>?>()))
            .Returns(new TUser { Id = UserId });

        var futureExp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        var expiredExp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3600;
        const long secondActiveTempKey = 555_666_777L;
        const long expiredTempKey = 888_999_000L;

        var devicesCol = MockCollection(() =>
        [
            new BsonDocument
            {
                ["PermAuthKeyId"] = PermAuthKeyId,
                ["TempAuthKeyId"] = MediaTempKeyId,
                ["TempAuthKeyExpiresAt"] = 0
            }
        ]);
        var authKeysCol = MockCollection(() =>
        [
            new BsonDocument { ["_id"] = "authkey-test-perm", ["AuthKeyId"] = PermAuthKeyId }
        ]);
        var eventsCol = MockCollection(() =>
        [
            new BsonDocument
            {
                ["AggregateId"] = "authkey-test-perm",
                ["Metadata"] = "{\"event_name\":\"BindTempAuthKeyToPermanentAuthKeyEvent\"}",
                ["Data"] = $"{{\"TempAuthKeyId\":{MediaTempKeyId},\"ExpiresAt\":{futureExp}}}"
            },
            new BsonDocument
            {
                ["AggregateId"] = "authkey-test-perm",
                ["Metadata"] = "{\"event_name\":\"BindTempAuthKeyToPermanentAuthKeyEvent\"}",
                ["Data"] = $"{{\"TempAuthKeyId\":{secondActiveTempKey},\"ExpiresAt\":{futureExp}}}"
            },
            new BsonDocument
            {
                ["AggregateId"] = "authkey-test-perm",
                ["Metadata"] = "{\"event_name\":\"BindTempAuthKeyToPermanentAuthKeyEvent\"}",
                ["Data"] = $"{{\"TempAuthKeyId\":{expiredTempKey},\"ExpiresAt\":{expiredExp}}}"
            },
            new BsonDocument
            {
                ["AggregateId"] = "authkey-test-perm",
                ["Metadata"] = "{\"event_name\":\"BindTempAuthKeyToPermanentAuthKeyEvent\"}",
                ["Data"] = $"{{\"TempAuthKeyId\":{GenericTempKeyId},\"ExpiresAt\":{futureExp}}}"
            }
        ]);

        var mongoDb = new Mock<IMongoDatabase>();
        mongoDb.Setup(x => x.GetCollection<BsonDocument>("eventflow-devicereadmodel", null)).Returns(devicesCol.Object);
        mongoDb.Setup(x => x.GetCollection<BsonDocument>("eventflow-authkeyreadmodel", null)).Returns(authKeysCol.Object);
        mongoDb.Setup(x => x.GetCollection<BsonDocument>("eventflow.events", null)).Returns(eventsCol.Object);

        var opts = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        opts.SetupGet(x => x.CurrentValue).Returns(new MyTelegramMessengerServerOptions { ThisDcId = 2 });

        var handler = new ImportAuthorizationHandler(
            new Mock<IHashHelper>().Object,
            cache.Object,
            eventBus.Object,
            userApp.Object,
            layered.Object,
            userConverter.Object,
            new Mock<IPhotoAppService>().Object,
            NullLogger<ImportAuthorizationHandler>.Instance,
            Mock.Of<MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard>(),
            opts.Object,
            mongoDb.Object);

        var result = Unwrap<Schema.Auth.IAuthorization>(await handler.HandleAsync(
            CreateInput(userId: 0, authKeyId: GenericTempKeyId, permAuthKeyId: PermAuthKeyId),
            new RequestImportAuthorization { Id = UserId, Bytes = authBytes }));

        result.ShouldBeOfType<Schema.Auth.TAuthorization>();
        publishedEvents.Count.ShouldBe(4);
        publishedEvents[0].ShouldBeOfType<UserSignInSuccessEvent>();

        var bindEvents = publishedEvents.Skip(1).Cast<BindUserIdToSessionEvent>().ToList();
        bindEvents.Count.ShouldBe(3);
        bindEvents.Select(e => e.AuthKeyId).ShouldBe([GenericTempKeyId, MediaTempKeyId, secondActiveTempKey], ignoreOrder: true);
        bindEvents.ShouldAllBe(e =>
            e.UserId == UserId &&
            e.PermAuthKeyId == PermAuthKeyId &&
            e.AccessHashKeyId == ExportedAccessHashKeyId);
        bindEvents.ShouldNotContain(e => e.AuthKeyId == expiredTempKey);
    }

    // ------------------------------------------------------------------
    // 3. Channels.ReadHistoryHandler clamping & empty channel handling
    // ------------------------------------------------------------------

    [Fact]
    public async Task ChannelsReadHistoryHandler_returns_true_when_TopMessageId_is_zero_and_clamps_stale_MaxId()
    {
        var resolver = new Mock<IChannelInputResolver>();
        resolver.Setup(x => x.ResolveChannelIdAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputChannel>()))
            .ReturnsAsync(ChannelId);

        var dialog = new Mock<IDialogReadModel>();
        dialog.SetupGet(x => x.ReadInboxMaxId).Returns(10);

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor.Setup(x => x.ProcessAsync(It.IsAny<GetDialogByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(dialog.Object);

        // Case A: empty/reset channel (TopMessageId == 0) -> returns TBoolTrue without MESSAGE_ID_INVALID
        var emptyChannel = new Mock<IChannelReadModel>();
        emptyChannel.SetupGet(x => x.ChannelId).Returns(ChannelId);
        emptyChannel.SetupGet(x => x.IsDeleted).Returns(false);
        emptyChannel.SetupGet(x => x.TopMessageId).Returns(0);

        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(x => x.GetAsync((long?)ChannelId)).ReturnsAsync(emptyChannel.Object);

        var commandBus = new Mock<ICommandBus>();
        var handler = new ChannelReadHistoryHandler(
            commandBus.Object,
            queryProcessor.Object,
            channelApp.Object,
            new PeerHelper(),
            resolver.Object);

        var emptyResult = Unwrap<IBool>(await handler.HandleAsync(
            CreateInput(),
            new MyTelegram.Schema.Channels.RequestReadHistory
            {
                Channel = new TInputChannel { ChannelId = ChannelId, AccessHash = 1 },
                MaxId = 42
            }));
        emptyResult.ShouldBeOfType<TBoolTrue>();

        // Case B: stale MaxId > TopMessageId (e.g. deleted message 50 when TopMessageId == 35) -> clamps to 35
        var activeChannel = new Mock<IChannelReadModel>();
        activeChannel.SetupGet(x => x.ChannelId).Returns(ChannelId);
        activeChannel.SetupGet(x => x.IsDeleted).Returns(false);
        activeChannel.SetupGet(x => x.Broadcast).Returns(true);
        activeChannel.SetupGet(x => x.TopMessageId).Returns(35);
        channelApp.Setup(x => x.GetAsync((long?)ChannelId)).ReturnsAsync(activeChannel.Object);

        UpdateReadChannelInboxCommand? publishedCmd = null;
        commandBus.Setup(x => x.PublishAsync(It.IsAny<UpdateReadChannelInboxCommand>(), It.IsAny<CancellationToken>()))
            .Callback<ICommand<DialogAggregate, DialogId, IExecutionResult>, CancellationToken>((cmd, _) =>
                publishedCmd = (UpdateReadChannelInboxCommand)cmd)
            .ReturnsAsync(ExecutionResult.Success());

        await handler.HandleAsync(
            CreateInput(),
            new MyTelegram.Schema.Channels.RequestReadHistory
            {
                Channel = new TInputChannel { ChannelId = ChannelId, AccessHash = 1 },
                MaxId = 50
            });

        publishedCmd.ShouldNotBeNull();
        publishedCmd!.MaxId.ShouldBe(35);
    }

    // ------------------------------------------------------------------
    // 4. Langpack empty LangPack fallback to DeviceType
    // ------------------------------------------------------------------

    [Fact]
    public async Task Langpack_handlers_fall_back_to_DeviceType_when_LangPack_is_empty()
    {
        var langRm = new Mock<ILanguageReadModel>();
        langRm.SetupGet(x => x.LanguageVersion).Returns(12);
        langRm.SetupGet(x => x.Name).Returns("English");
        langRm.SetupGet(x => x.NativeName).Returns("English");
        langRm.SetupGet(x => x.LanguageCode).Returns("en");
        langRm.SetupGet(x => x.PluralCode).Returns("en");
        langRm.SetupGet(x => x.TranslatedCount).Returns(100);
        langRm.SetupGet(x => x.TranslationsUrl).Returns("https://translations.local/en");

        var langCache = new Mock<ILanguageCacheService>();
        langCache.Setup(x => x.GetLanguageAsync("en", "android")).ReturnsAsync(langRm.Object);
        langCache.Setup(x => x.GetLanguageTextAsync("en", "android")).ReturnsAsync([]);
        langCache.Setup(x => x.GetLanguageDifferenceAsync("en", "android", 1)).ReturnsAsync([]);
        langCache.Setup(x => x.GetLanguageTextsAsync("en", "android", It.IsAny<IEnumerable<string>>())).ReturnsAsync([]);

        var converter = new Mock<ILangPackStringConverterService>();
        converter.Setup(x => x.ToLangPackStrings(It.IsAny<IReadOnlyCollection<LanguageTextItem>>()))
            .Returns([]);

        var input = CreateInput(deviceType: DeviceType.Android);

        var getLangPack = new GetLangPackHandler(langCache.Object, converter.Object);
        var packDiff = Unwrap<TLangPackDifference>(await getLangPack.HandleAsync(
            input, new RequestGetLangPack { LangPack = "", LangCode = "en" }));
        packDiff.Version.ShouldBe(12);

        var getDiff = new LangpackGetDifferenceHandler(langCache.Object, converter.Object);
        var diff = Unwrap<TLangPackDifference>(await getDiff.HandleAsync(
            input, new MyTelegram.Schema.Langpack.RequestGetDifference { LangPack = "  ", LangCode = "en", FromVersion = 1 }));
        diff.Version.ShouldBe(1);

        var getLang = new GetLanguageHandler(langCache.Object);
        var lang = Unwrap<TLangPackLanguage>(await getLang.HandleAsync(
            input, new RequestGetLanguage { LangPack = "", LangCode = "en" }));
        lang.LangCode.ShouldBe("en");

        var getStrings = new GetStringsHandler(langCache.Object, converter.Object);
        var strings = Unwrap<TVector<ILangPackString>>(await getStrings.HandleAsync(
            input, new RequestGetStrings { LangPack = "", LangCode = "en", Keys = ["Hello"] }));
        strings.Count.ShouldBe(1);
        strings[0].ShouldBeOfType<TLangPackStringDeleted>();

        // DeviceType.Unknown with empty LangPack falls back to "android"
        var unknownInput = CreateInput(deviceType: DeviceType.Unknown);
        var unknownPack = Unwrap<TLangPackDifference>(await getLangPack.HandleAsync(
            unknownInput, new RequestGetLangPack { LangPack = "", LangCode = "en" }));
        unknownPack.Version.ShouldBe(12);

        // Platform without "en" (e.g. Desktop) with empty LangPack falls back to "android"
        var desktopInput = CreateInput(deviceType: DeviceType.Desktop);
        var desktopPack = Unwrap<TLangPackDifference>(await getLangPack.HandleAsync(
            desktopInput, new RequestGetLangPack { LangPack = "", LangCode = "en" }));
        desktopPack.Version.ShouldBe(12);

        // Explicit invalid LangPack still throws LANG_PACK_INVALID
        (await Should.ThrowAsync<RpcException>(() => getLangPack.HandleAsync(
            unknownInput, new RequestGetLangPack { LangPack = "nonexistent_pack", LangCode = "en" })))
            .RpcError.Message.ShouldBe("LANG_PACK_INVALID");
    }

    // ------------------------------------------------------------------
    // 5. GetGiveawayInfoHandler legacy MsgId == 0 matching & backfill
    // ------------------------------------------------------------------

    [Fact]
    public async Task GetGiveawayInfoHandler_matches_legacy_unlinked_giveaway_and_backfills_MsgId()
    {
        const int msgId = 8;
        const int startDate = 1_796_800_000;
        const int untilDate = 1_797_800_000;

        var channel = new Mock<IChannelReadModel>();
        channel.SetupGet(x => x.ChannelId).Returns(ChannelId);
        channel.SetupGet(x => x.UserName).Returns("public_chan");
        channel.SetupGet(x => x.IsDeleted).Returns(false);
        channel.SetupGet(x => x.AdminList).Returns([]);

        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(x => x.GetAsync((long?)ChannelId)).ReturnsAsync(channel.Object);
        channelApp.Setup(x => x.GetListAsync(It.IsAny<IEnumerable<long>>())).ReturnsAsync([channel.Object]);

        var giveawayMedia = new TMessageMediaGiveaway
        {
            Channels = [ChannelId],
            Quantity = 2,
            Stars = 500,
            UntilDate = untilDate
        };
        var msgRm = new Mock<IMessageReadModel>();
        msgRm.SetupGet(x => x.Date).Returns(startDate);
        msgRm.SetupGet(x => x.Media2).Returns(giveawayMedia);

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor.Setup(x => x.ProcessAsync(It.IsAny<GetMessageByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(msgRm.Object);

        var legacyDoc = new BsonDocument
        {
            ["_id"] = "giveaway-legacy-1",
            ["ChannelId"] = ChannelId,
            ["MsgId"] = 0,
            ["Winners"] = 2,
            ["Stars"] = 500L,
            ["StartDate"] = startDate + 2,
            ["UntilDate"] = untilDate,
            ["Finished"] = false,
            ["Channels"] = new BsonArray { ChannelId }
        };

        var findCall = 0;
        var giveawaysCol = new Mock<IMongoCollection<BsonDocument>>();
        giveawaysCol.Setup(x => x.FindAsync(
                It.IsAny<FilterDefinition<BsonDocument>>(),
                It.IsAny<FindOptions<BsonDocument, BsonDocument>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                findCall++;
                // Call 1: exact MsgId lookup -> empty; Call 2: legacy MsgId <= 0 + UntilDate lookup -> legacyDoc
                return findCall == 1 ? CreateCursor([]) : CreateCursor([legacyDoc]);
            });
        giveawaysCol.Setup(x => x.UpdateOneAsync(
                It.IsAny<FilterDefinition<BsonDocument>>(),
                It.IsAny<UpdateDefinition<BsonDocument>>(),
                It.IsAny<UpdateOptions>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));

        var msgCol = MockCollection(() =>
        [
            new BsonDocument { ["OwnerPeerId"] = ChannelId, ["MessageId"] = msgId, ["Date"] = startDate }
        ]);
        var memberCol = MockCollection(() => []);

        var db = new Mock<IMongoDatabase>();
        db.Setup(x => x.GetCollection<BsonDocument>("giveaways", null)).Returns(giveawaysCol.Object);
        db.Setup(x => x.GetCollection<BsonDocument>("eventflow-messagereadmodel", null)).Returns(msgCol.Object);
        db.Setup(x => x.GetCollection<BsonDocument>("eventflow-channelmemberreadmodel", null)).Returns(memberCol.Object);

        var boostService = new Mock<IBoostService>();
        var handler = new GetGiveawayInfoHandler(
            db.Object,
            new PeerHelper(),
            Mock.Of<IAccessHashHelper2>(),
            queryProcessor.Object,
            channelApp.Object,
            Mock.Of<IUserAppService>(),
            Mock.Of<ICountryHelper>(),
            boostService.Object);

        var result = Unwrap<MyTelegram.Schema.Payments.IGiveawayInfo>(await handler.HandleAsync(
            CreateInput(),
            new RequestGetGiveawayInfo
            {
                Peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 1 },
                MsgId = msgId
            }));

        result.ShouldBeOfType<TGiveawayInfo>().StartDate.ShouldBe(startDate + 2);
        giveawaysCol.Verify(x => x.UpdateOneAsync(
            It.IsAny<FilterDefinition<BsonDocument>>(),
            It.IsAny<UpdateDefinition<BsonDocument>>(),
            It.IsAny<UpdateOptions>(),
            It.IsAny<CancellationToken>()), Times.Once);
        boostService.Verify(x => x.UpdateGiveawayBoostMessageIdAsync("giveaway-legacy-1", msgId), Times.Once);
    }

    // ------------------------------------------------------------------
    // 6. SendVoteHandler returns MESSAGE_ID_INVALID when poll is missing
    // ------------------------------------------------------------------

    [Fact]
    public async Task SendVoteHandler_throws_MESSAGE_ID_INVALID_when_poll_message_not_found()
    {
        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor.Setup(x => x.ProcessAsync(It.IsAny<GetPollIdByMessageIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long?)null);

        var handler = new SendVoteHandler(
            Mock.Of<ICommandBus>(),
            queryProcessor.Object,
            new PeerHelper(),
            Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IMessageAppService>(),
            Mock.Of<IChannelAppService>());

        var ex = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(
            CreateInput(),
            new RequestSendVote
            {
                Peer = new TInputPeerUser { UserId = 2_010_002L, AccessHash = 1 },
                MsgId = 999,
                Options = ["0"]
            }));

        ex.RpcError.Message.ShouldBe("MESSAGE_ID_INVALID");
    }

    // ------------------------------------------------------------------
    // 7. ReadFeedHandler monotonic persistence, shared flags & push
    // ------------------------------------------------------------------

    [Fact]
    public async Task ReadFeedHandler_persists_monotonically_sets_shared_flags_and_pushes_to_other_sessions()
    {
        var channel = new Mock<IChannelReadModel>();
        channel.SetupGet(x => x.ChannelId).Returns(ChannelId);
        channel.SetupGet(x => x.IsDeleted).Returns(false);

        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(x => x.GetAsync((long?)ChannelId)).ReturnsAsync(channel.Object);
        channelApp.Setup(x => x.SendRpcErrorIfNoReadAccessAsync(It.IsAny<IRequestInput>(), channel.Object))
            .ReturnsAsync(false);

        BsonDocument? stored = null;
        var col = MockCollection(() => stored == null ? [] : [stored]);
        col.Setup(x => x.ReplaceOneAsync(
                It.IsAny<FilterDefinition<BsonDocument>>(),
                It.IsAny<BsonDocument>(),
                It.IsAny<ReplaceOptions>(),
                It.IsAny<CancellationToken>()))
            .Callback<FilterDefinition<BsonDocument>, BsonDocument, ReplaceOptions, CancellationToken>((_, doc, _, _) =>
                stored = doc)
            .ReturnsAsync(new ReplaceOneResult.Acknowledged(1, 1, null));

        var db = new Mock<IMongoDatabase>();
        db.Setup(x => x.GetCollection<BsonDocument>(ReadFeedHandler.CollectionName, null)).Returns(col.Object);
        // No subscribed news channels means the correct unread and muted-unread counts are both zero.
        db.Setup(x => x.GetCollection<BsonDocument>("user_channel_news", null))
            .Returns(MockCollection(() => []).Object);

        var pushed = new List<(Peer Peer, IObject Data, long ExcludeAuthKeyId)>();
        var sender = new Mock<IObjectMessageSender>();
        sender.Setup(x => x.PushMessageToPeerAsync(
                It.IsAny<Peer>(), It.IsAny<TUpdates>(), It.IsAny<long?>(), It.IsAny<long?>(),
                It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int?>(),
                It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()))
            .Callback<Peer, TUpdates, long?, long?, long?, long?, int, int?, long, PushData?, List<long>?>(
                (peer, data, excludeKey, _, _, _, _, _, _, _, _) => pushed.Add((peer, data, excludeKey ?? 0)))
            .Returns(Task.CompletedTask);

        var sources = new Mock<MyTelegram.Messenger.Services.Feed.IFeedSources>();
        sources.Setup(x => x.ResolveAsync(It.IsAny<long>(), 0, null))
            .ReturnsAsync((new TFeedSettings { FilterIds = [] }, (IReadOnlyCollection<long>)Array.Empty<long>()));
        var handler = new ReadFeedHandler(channelApp.Object, db.Object, sender.Object, sources.Object);

        // Invalid filter_id -> FILTER_ID_INVALID
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(), new RequestReadFeed
        {
            FilterId = -1,
            MaxPosition = new TFeedPosition { Date = 1000, Peer = new TPeerChannel { ChannelId = ChannelId }, Id = 1 }
        }))).RpcError.Message.ShouldBe("FILTER_ID_INVALID");

        // Advance to Date=2000, Id=26
        var res = Unwrap<TUpdates>(await handler.HandleAsync(CreateInput(), new RequestReadFeed
        {
            FilterId = 0,
            MaxPosition = new TFeedPosition { Date = 2000, Peer = new TPeerChannel { ChannelId = ChannelId }, Id = 26 }
        }));

        var update = res.Updates.ShouldHaveSingleItem().ShouldBeOfType<TUpdateReadFeed>();
        update.UnreadCount.ShouldBe(0);
        update.UnreadMutedCount.ShouldBe(0);
        // Verify TL serialization succeeds (both bit-0 fields populated)
        res.ToBytes().Length.ShouldBeGreaterThan(0);

        stored.ShouldNotBeNull();
        stored!["max_date"].AsInt32.ShouldBe(2000);
        stored["max_msg_id"].AsInt32.ShouldBe(26);
        pushed.ShouldHaveSingleItem().ExcludeAuthKeyId.ShouldBe(PermAuthKeyId);

        // Older position Date=1900, Id=25 must NOT overwrite stored newer position
        var older = Unwrap<TUpdates>(await handler.HandleAsync(CreateInput(), new RequestReadFeed
        {
            FilterId = 0,
            MaxPosition = new TFeedPosition { Date = 1900, Peer = new TPeerChannel { ChannelId = ChannelId }, Id = 25 }
        }));
        older.Updates.OfType<TUpdateReadFeed>().Single().MaxPosition.Date.ShouldBe(2000);
        stored["max_date"].AsInt32.ShouldBe(2000);
        stored["max_msg_id"].AsInt32.ShouldBe(26);
    }

    // ------------------------------------------------------------------
    // 8. EditChannelNewsHandler persists preference & sets InNews flag
    // ------------------------------------------------------------------

    [Fact]
    public async Task EditChannelNewsHandler_persists_preference_sets_InNews_and_pushes_update()
    {
        var resolver = new Mock<IChannelInputResolver>();
        resolver.Setup(x => x.ResolveChannelIdAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputChannel>()))
            .ReturnsAsync(ChannelId);

        var channel = new Mock<IChannelReadModel>();
        channel.SetupGet(x => x.ChannelId).Returns(ChannelId);
        channel.SetupGet(x => x.IsDeleted).Returns(false);

        var channelApp = new Mock<IChannelAppService>();
        channelApp.Setup(x => x.GetAsync((long?)ChannelId)).ReturnsAsync(channel.Object);
        channelApp.Setup(x => x.SendRpcErrorIfNoReadAccessAsync(It.IsAny<IRequestInput>(), channel.Object))
            .ReturnsAsync(false);

        var chatConverter = new Mock<IChatConverterService>();
        chatConverter.Setup(x => x.ToChannelResponseAsync(
                It.IsAny<IRequestWithAccessHashKeyId>(), channel.Object,
                It.IsAny<IPhotoReadModel?>(), It.IsAny<IChannelMemberReadModel?>(), It.IsAny<bool?>()))
            .ReturnsAsync(new TChannel { Id = ChannelId, Title = "News Channel", Photo = new TChatPhotoEmpty(), Date = 100 });

        BsonDocument? savedDoc = null;
        var col = new Mock<IMongoCollection<BsonDocument>>();
        col.Setup(x => x.ReplaceOneAsync(
                It.IsAny<FilterDefinition<BsonDocument>>(),
                It.IsAny<BsonDocument>(),
                It.IsAny<ReplaceOptions>(),
                It.IsAny<CancellationToken>()))
            .Callback<FilterDefinition<BsonDocument>, BsonDocument, ReplaceOptions, CancellationToken>((_, doc, _, _) =>
                savedDoc = doc)
            .ReturnsAsync(new ReplaceOneResult.Acknowledged(1, 1, null));

        var db = new Mock<IMongoDatabase>();
        db.Setup(x => x.GetCollection<BsonDocument>(EditChannelNewsHandler.CollectionName, null)).Returns(col.Object);

        IObject? pushedPayload = null;
        var sender = new Mock<IObjectMessageSender>();
        sender.Setup(x => x.PushMessageToPeerAsync(
                It.IsAny<Peer>(), It.IsAny<TUpdates>(), It.IsAny<long?>(), It.IsAny<long?>(),
                It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int?>(),
                It.IsAny<long>(), It.IsAny<PushData?>(), It.IsAny<List<long>?>()))
            .Callback<Peer, TUpdates, long?, long?, long?, long?, int, int?, long, PushData?, List<long>?>(
                (_, data, _, _, _, _, _, _, _, _, _) => pushedPayload = data)
            .Returns(Task.CompletedTask);

        var handler = new EditChannelNewsHandler(
            resolver.Object,
            channelApp.Object,
            Mock.Of<IPhotoAppService>(),
            Mock.Of<IQueryProcessor>(),
            chatConverter.Object,
            db.Object,
            sender.Object);

        var res = Unwrap<TUpdates>(await handler.HandleAsync(
            CreateInput(),
            new RequestEditChannelNews
            {
                Channel = new TInputChannel { ChannelId = ChannelId, AccessHash = 1 },
                News = true
            }));

        savedDoc.ShouldNotBeNull();
        savedDoc!["in_news"].AsBoolean.ShouldBeTrue();
        var returnedChannel = res.Chats.ShouldHaveSingleItem().ShouldBeOfType<TChannel>();
        returnedChannel.InNews.ShouldBeTrue();
        res.Updates.ShouldHaveSingleItem().ShouldBeOfType<TUpdateChannel>().ChannelId.ShouldBe(ChannelId);

        var pushed = pushedPayload.ShouldBeOfType<TUpdates>();
        pushed.Chats.ShouldBeEmpty();
        pushed.Updates.ShouldHaveSingleItem().ShouldBeOfType<TUpdateChannel>().ChannelId.ShouldBe(ChannelId);
    }

    // ------------------------------------------------------------------
    // 9. ReportFeedEventsHandler validates, deduplicates checks, inserts
    // ------------------------------------------------------------------

    [Fact]
    public async Task ReportFeedEventsHandler_validates_deduplicates_access_hash_checks_and_inserts_batch()
    {
        var accessHashHelper = new Mock<IAccessHashHelper2>();
        List<BsonDocument>? inserted = null;
        var col = new Mock<IMongoCollection<BsonDocument>>();
        col.Setup(x => x.InsertManyAsync(
                It.IsAny<IEnumerable<BsonDocument>>(),
                It.IsAny<InsertManyOptions>(),
                It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<BsonDocument>, InsertManyOptions, CancellationToken>((docs, _, _) =>
                inserted = docs.ToList())
            .Returns(Task.CompletedTask);

        var db = new Mock<IMongoDatabase>();
        db.Setup(x => x.GetCollection<BsonDocument>(ReportFeedEventsHandler.CollectionName, null)).Returns(col.Object);

        var queryProcessor = new Mock<IQueryProcessor>();
        queryProcessor.Setup(x => x.ProcessAsync(
                It.IsAny<GetMessagesByOwnerAndMessageIdListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GetMessagesByOwnerAndMessageIdListQuery query, CancellationToken _) =>
                (IReadOnlyCollection<IMessageReadModel>)query.MessageIdList.Select(id =>
                    Mock.Of<IMessageReadModel>(message => message.Post && message.OwnerPeerId == query.OwnerPeerId &&
                        message.MessageId == id)).ToList());

        var handler = new ReportFeedEventsHandler(new PeerHelper(), accessHashHelper.Object, queryProcessor.Object, db.Object);

        var emptyRes = Unwrap<IBool>(await handler.HandleAsync(CreateInput(),
            new RequestReportFeedEvents { Events = [] }));
        emptyRes.ShouldBeOfType<TBoolTrue>();

        // Missing Action -> MESSAGE_ID_INVALID
        (await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateInput(), new RequestReportFeedEvents
        {
            Events =
            [
                new TInputFeedEvent
                {
                    Peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 1 },
                    MsgId = 5,
                    Action = "",
                    Surface = "channel"
                }
            ]
        }))).RpcError.Message.ShouldBe("MESSAGE_ID_INVALID");

        // Two events for the same peer -> CheckAccessHashAsync invoked once, 2 docs inserted
        var peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 123 };
        var res = Unwrap<IBool>(await handler.HandleAsync(CreateInput(), new RequestReportFeedEvents
        {
            Events =
            [
                new TInputFeedEvent { Peer = peer, MsgId = 25, Action = "list_view", Surface = "chat_list", DurationMs = 3110 },
                new TInputFeedEvent { Peer = peer, MsgId = 25, Action = "list_view", Surface = "chat_list" },
                new TInputFeedEvent { Peer = peer, MsgId = 26, Action = "open_media", Surface = "channel", Kind = "photo", DurationMs = 863 }
            ]
        }));

        res.ShouldBeOfType<TBoolTrue>();
        accessHashHelper.Verify(x => x.CheckAccessHashAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputPeer>()), Times.Once);
        inserted.ShouldNotBeNull();
        inserted!.Count.ShouldBe(2);
        inserted[1]["kind"].AsString.ShouldBe("photo");
    }

    // ------------------------------------------------------------------
    // 10. GetVoipModelsHandler returns empty or hydrated models
    // ------------------------------------------------------------------

    [Fact]
    public async Task GetVoipModelsHandler_returns_empty_when_no_rows_and_hydrates_configured_models()
    {
        var rows = new List<BsonDocument>();
        var col = MockCollection(() => rows);
        var db = new Mock<IMongoDatabase>();
        db.Setup(x => x.GetCollection<BsonDocument>(GetVoipModelsHandler.CollectionName, null)).Returns(col.Object);

        var docRm = new Mock<IDocumentReadModel>();
        docRm.SetupGet(x => x.DocumentId).Returns(5001L);

        var docReader = new Mock<IDocumentReader>();
        docReader.Setup(x => x.GetAsync(It.IsAny<IReadOnlyCollection<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<long, IDocumentReadModel> { [5001L] = docRm.Object });
        docReader.Setup(x => x.Map(docRm.Object))
            .Returns(new TDocument
            {
                Id = 5001L,
                MimeType = "application/octet-stream",
                Size = 1024,
                DcId = 2,
                Thumbs = [],
                VideoThumbs = [],
                Attributes = []
            });

        var accessHashHelper = new Mock<IAccessHashHelper2>();
        accessHashHelper.Setup(x => x.GenerateAccessHash(UserId, ExportedAccessHashKeyId, 5001L, AccessHashType.Document))
            .Returns(42_424_242L);

        var fileRefHelper = new Mock<IFileReferenceHelper>();
        fileRefHelper.Setup(x => x.Create(AccessHashType.Document, 5001L))
            .Returns([9, 8, 7]);

        var handler = new GetVoipModelsHandler(db.Object, docReader.Object, accessHashHelper.Object, fileRefHelper.Object);

        // No configured rows -> empty vector
        var empty = Unwrap<TVector<IVoipModel>>(await handler.HandleAsync(CreateInput(), new RequestGetVoipModels { Version = 1 }));
        empty.ShouldBeEmpty();

        // Configured row version 2 -> hydrated TVoipModel with stamped AccessHash & FileReference
        rows.Add(new BsonDocument { ["document_id"] = 5001L, ["version"] = 2 });
        var models = Unwrap<TVector<IVoipModel>>(await handler.HandleAsync(CreateInput(), new RequestGetVoipModels { Version = 1 }));
        var model = models.ShouldHaveSingleItem().ShouldBeOfType<TVoipModel>();
        model.Version.ShouldBe(2);
        var doc = model.Document.ShouldBeOfType<TDocument>();
        doc.Id.ShouldBe(5001L);
        doc.AccessHash.ShouldBe(42_424_242L);
        doc.FileReference.ToArray().ShouldBe([9, 8, 7]);
    }

    // ------------------------------------------------------------------
    // 11. SendStoryHandler hydrates real photo sizes via IStoryResponseBuilder
    // ------------------------------------------------------------------

    [Fact]
    public async Task SendStoryHandler_hydrates_real_photo_sizes_via_StoryResponseBuilder()
    {
        const long photoId = 6_211_149_495_206_919_893L;

        var idGenerator = new Mock<IIdGenerator>();
        idGenerator.Setup(x => x.NextIdAsync(IdType.StoryId, UserId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(3005);

        using var mongo = MyTelegram.Messenger.Tests.Stats.EmbeddedMongoServer.Start();
        var db = new Mock<IMongoDatabase>();
        db.Setup(x => x.GetCollection<StoryDocument>("stories", null))
            .Returns(mongo.Database.GetCollection<StoryDocument>("stories"));

        var userRm = new Mock<IUserReadModel>();
        userRm.SetupGet(x => x.Premium).Returns(true);
        var userApp = new Mock<IUserAppService>();
        userApp.Setup(x => x.GetAsync((long?)UserId)).ReturnsAsync(userRm.Object);

        var storyAccess = new Mock<IStoryAccessService>();
        storyAccess.Setup(x => x.ResolveOwnedPeerAsync(It.IsAny<IInputPeer?>(), UserId, StoryRight.Post))
            .ReturnsAsync((UserId, StoryHelper.PeerTypeUser));

        var storyMedia = new Mock<IStoryMediaService>();
        storyMedia.Setup(x => x.SaveStoryMediaAsync(It.IsAny<IInputMedia>(), UserId))
            .ReturnsAsync(new StoryMediaInfo
            {
                MediaType = 1,
                FileId = photoId,
                AccessHash = 777L,
                FileReference = [1, 2, 3],
                DcId = 2,
                Size = 786,
                StrippedThumbBytes = [1, 1, 1]
            });

        var entityService = new Mock<IMessageEntityService>();
        entityService.Setup(x => x.ProcessAsync(
                It.IsAny<string?>(), It.IsAny<IEnumerable<IMessageEntity>?>(),
                It.IsAny<Peer?>(), It.IsAny<MessageEntityProcessingOptions?>()))
            .ReturnsAsync(MessageEntityProcessingResult.Empty);

        var fileRefHelper = new Mock<IFileReferenceHelper>();
        fileRefHelper.Setup(x => x.Create(AccessHashType.Photo, photoId)).Returns([4, 5, 6]);

        var photoRm = new Mock<IPhotoReadModel>();
        photoRm.SetupGet(x => x.PhotoId).Returns(photoId);
        photoRm.SetupGet(x => x.Sizes).Returns([new PhotoSize(64, 64, 786, "m")]);

        var responseBuilder = new Mock<IStoryResponseBuilder>();
        responseBuilder.Setup(x => x.GetStoryPhotosAsync(It.IsAny<IEnumerable<StoryDocument>>()))
            .ReturnsAsync(new Dictionary<long, IPhotoReadModel> { [photoId] = photoRm.Object });

        var handler = new SendStoryHandler(
            idGenerator.Object,
            db.Object,
            Mock.Of<IMetricsStore>(),
            userApp.Object,
            Mock.Of<ITokenizer>(),
            storyAccess.Object,
            Mock.Of<IStoryAlbumService>(),
            new StoryConfigProvider(new AppConfigHelper()),
            storyMedia.Object,
            Mock.Of<IStoryUpdatesSender>(),
            entityService.Object,
            fileRefHelper.Object,
            Mock.Of<IBoostLevelCalculator>(),
            storyResponseBuilder: responseBuilder.Object);

        var res = Unwrap<TUpdates>(await handler.HandleAsync(
            CreateInput(),
            new RequestSendStory
            {
                Peer = new TInputPeerSelf(),
                Media = new TInputMediaUploadedPhoto
                {
                    File = new TInputFile { Id = 1L, Parts = 1, Name = "tiny.jpg", Md5Checksum = string.Empty }
                },
                PrivacyRules = [new TInputPrivacyValueAllowAll()],
                RandomId = 12345L
            }));

        var updateStory = res.Updates.OfType<TUpdateStory>().ShouldHaveSingleItem();
        var item = updateStory.Story.ShouldBeOfType<TStoryItem>();
        var photo = item.Media.ShouldBeOfType<TMessageMediaPhoto>().Photo.ShouldBeOfType<TPhoto>();
        var sizeTypes = photo.Sizes.Select(s => s.Type).ToList();
        sizeTypes.ShouldBe(["i", "m"]);
    }
}
