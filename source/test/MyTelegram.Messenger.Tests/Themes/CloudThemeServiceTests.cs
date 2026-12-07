using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Core;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Themes;
using MyTelegram.Messenger.Services.WallPapers;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Schema;
using MyTelegram.Schema.Account;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Themes;

public class CloudThemeServiceTests
{
    private const long UserA = 2_000_001;
    private const long UserB = 2_000_002;
    private const long UserAKey1 = 10_001;

    private static long ExpectedHash(long userId, long targetId, AccessHashType type) =>
        (userId * 31) ^ (targetId * 17) ^ ((long)type * 97);

    [RequiresMongoDbFact]
    public async Task CreateTheme_dry_run_with_InputDocumentEmpty_validates_title_slug_then_throws_THEME_FILE_INVALID()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var (service, _) = CreateService(mongo.Database);

        // tdesktop sends createTheme(slug, title, InputDocumentEmpty) before uploading.
        var badTitle = await Should.ThrowAsync<RpcException>(() =>
            service.CreateThemeAsync(MakeInput(UserA), "valid_slug", "   ", new TInputDocumentEmpty(), null));
        badTitle.RpcError.Message.ShouldBe("THEME_TITLE_INVALID");

        var badSlug = await Should.ThrowAsync<RpcException>(() =>
            service.CreateThemeAsync(MakeInput(UserA), "bad", "My Theme", new TInputDocumentEmpty(), null));
        badSlug.RpcError.Message.ShouldBe("THEME_SLUG_INVALID");

        var dryRunOk = await Should.ThrowAsync<RpcException>(() =>
            service.CreateThemeAsync(MakeInput(UserA), "valid_slug_1", "My Theme", new TInputDocumentEmpty(), null));
        dryRunOk.RpcError.Message.ShouldBe("THEME_FILE_INVALID");

        // No theme row may have been created by the dry-run pre-check.
        (await mongo.Database.GetCollection<BsonDocument>("themes")
            .CountDocumentsAsync(Builders<BsonDocument>.Filter.Empty)).ShouldBe(0);
    }

    [RequiresMongoDbFact]
    public async Task CreateTheme_with_document_and_settings_and_wallpaper_round_trips_and_enforces_slug_uniqueness()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var (service, _) = CreateService(mongo.Database);
        await SeedDocumentAsync(mongo.Database, docId: 5001, accessHash: 9001, mime: "application/x-tgtheme-android", fileName: "theme.attheme", userId: UserA, format: "android");
        await SeedWallPaperAsync(mongo.Database, wallPaperId: 7001, slug: "ocean_pattern", docId: 7101);

        var settings = new TVector<IInputThemeSettings>
        {
            new TInputThemeSettings
            {
                BaseTheme = new TBaseThemeDay(),
                AccentColor = 0x3390EC,
                OutboxAccentColor = 0x4FA8F5,
                MessageColorsAnimated = true,
                MessageColors = new TVector<int>(0x3390EC, 0x6FB1F6),
                Wallpaper = new TInputWallPaperSlug { Slug = "ocean_pattern" },
                WallpaperSettings = new TWallPaperSettings
                {
                    Blur = true,
                    Motion = true,
                    BackgroundColor = 0x112233,
                    SecondBackgroundColor = 0x445566,
                    Rotation = 90,
                    Intensity = 50
                }
            },
            new TInputThemeSettings
            {
                BaseTheme = new TBaseThemeTinted(),
                AccentColor = 0x2B7EC1,
                Wallpaper = new TInputWallPaperNoFile { Id = 0 },
                WallpaperSettings = new TWallPaperSettings
                {
                    BackgroundColor = 0x0F0F0F,
                    Intensity = 0
                }
            }
        };

        // Session-bound HMAC access hash (different from raw DB AccessHash 9001) must succeed.
        var created = (await service.CreateThemeAsync(
            MakeInput(UserA),
            slug: "",
            title: "Моя Тема",
            document: new TInputDocument
            {
                Id = 5001,
                AccessHash = ExpectedHash(UserA, 5001, AccessHashType.Document),
                FileReference = Array.Empty<byte>()
            },
            settings: settings)).ShouldBeOfType<TTheme>();

        created.Creator.ShouldBeTrue();
        created.Title.ShouldBe("Моя Тема");
        ThemeFormatHelper.IsValidSlug(created.Slug).ShouldBeTrue();
        created.Document.ShouldBeOfType<TDocument>().Id.ShouldBe(5001);
        created.Settings.ShouldNotBeNull();
        created.Settings!.Count.ShouldBe(2);

        var daySetting = created.Settings[0].ShouldBeOfType<TThemeSettings>();
        daySetting.BaseTheme.ShouldBeOfType<TBaseThemeDay>();
        daySetting.OutboxAccentColor.ShouldBe(0x4FA8F5);
        daySetting.Wallpaper.ShouldBeOfType<TWallPaper>().Slug.ShouldBe("ocean_pattern");
        var wpSettings = daySetting.Wallpaper!.ShouldBeOfType<TWallPaper>().Settings.ShouldBeOfType<TWallPaperSettings>();
        wpSettings.Blur.ShouldBeTrue();
        wpSettings.Motion.ShouldBeTrue();
        wpSettings.SecondBackgroundColor.ShouldBe(0x445566);

        var darkSetting = created.Settings[1].ShouldBeOfType<TThemeSettings>();
        darkSetting.BaseTheme.ShouldBeOfType<TBaseThemeTinted>();
        darkSetting.Wallpaper.ShouldBeOfType<TWallPaperNoFile>().Id.ShouldBe(0);

        // Wrong document access hash -> THEME_FILE_INVALID.
        var badDocHash = await Should.ThrowAsync<RpcException>(() =>
            service.CreateThemeAsync(MakeInput(UserA), "other_valid_slug", "Bad Hash",
                new TInputDocument { Id = 5001, AccessHash = 12345, FileReference = Array.Empty<byte>() }, null));
        badDocHash.RpcError.Message.ShouldBe("THEME_FILE_INVALID");

        // Duplicate explicit slug must return THEME_SLUG_OCCUPIED, not silently rename.
        var dup = await Should.ThrowAsync<RpcException>(() =>
            service.CreateThemeAsync(MakeInput(UserB), created.Slug, "Other", new TInputDocumentEmpty(), null));
        dup.RpcError.Message.ShouldBe("THEME_SLUG_OCCUPIED");
    }

    [RequiresMongoDbFact]
    public async Task GetThemes_never_leaks_other_users_private_themes_and_honors_hash_and_defaults()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var (service, _) = CreateService(mongo.Database);
        await SeedDocumentAsync(mongo.Database, 5002, 9002, "application/x-tgtheme-android", "a.attheme", UserA, "android");

        await service.CreateThemeAsync(MakeInput(UserA), "user_a_private", "Private A",
            new TInputDocument { Id = 5002, AccessHash = ExpectedHash(UserA, 5002, AccessHashType.Document), FileReference = Array.Empty<byte>() }, null);

        // User B has 0 saved themes: must get an empty list (never User A's private theme, never NotModified for hash=0).
        var bThemes = (await service.GetThemesAsync(UserB, "android", 0)).ShouldBeOfType<TThemes>();
        bThemes.Themes.Count.ShouldBe(0);
        bThemes.Hash.ShouldBe(0);

        // User A gets their theme with a stable non-zero hash; requoting returns ThemesNotModified.
        var aThemes = (await service.GetThemesAsync(UserA, "android", 0)).ShouldBeOfType<TThemes>();
        aThemes.Themes.Count.ShouldBe(1);
        aThemes.Hash.ShouldNotBe(0);
        aThemes.Themes[0].ShouldBeOfType<TTheme>().Document.ShouldBeOfType<TDocument>().Id.ShouldBe(5002);

        var aRequote = await service.GetThemesAsync(UserA, "android", aThemes.Hash);
        aRequote.ShouldBeOfType<TThemesNotModified>();

        // Asking with a different format omits the android document rather than sending wrong-format media.
        var aDesktop = (await service.GetThemesAsync(UserA, "tdesktop", 0)).ShouldBeOfType<TThemes>();
        aDesktop.Themes.Count.ShouldBe(1);
        aDesktop.Themes[0].ShouldBeOfType<TTheme>().Document.ShouldBeNull();
    }

    [RequiresMongoDbFact]
    public async Task UpdateTheme_preserves_other_format_documents_and_pushes_updateTheme_to_installers()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var (service, sender) = CreateService(mongo.Database);
        await SeedDocumentAsync(mongo.Database, 6001, 8001, "application/x-tgtheme-android", "a.attheme", UserA, "android");
        await SeedDocumentAsync(mongo.Database, 6002, 8002, "application/x-tgtheme-tdesktop", "d.tdesktop-theme", UserA, "tdesktop");

        var created = (TTheme)await service.CreateThemeAsync(MakeInput(UserA), "multi_platform", "Multi",
            new TInputDocument { Id = 6001, AccessHash = ExpectedHash(UserA, 6001, AccessHashType.Document), FileReference = Array.Empty<byte>() }, null);
        var inputThemeA = new TInputTheme { Id = created.Id, AccessHash = ExpectedHash(UserA, created.Id, AccessHashType.Theme) };
        var inputThemeB = new TInputTheme { Id = created.Id, AccessHash = ExpectedHash(UserB, created.Id, AccessHashType.Theme) };

        // User B installs the theme in android format; User A installs in tdesktop format.
        await service.InstallThemeAsync(MakeInput(UserB), dark: false, inputThemeB, "android", null);
        await service.InstallThemeAsync(MakeInput(UserA), dark: false, inputThemeA, "tdesktop", null);

        // Non-creator cannot update.
        var forbidden = await Should.ThrowAsync<RpcException>(() =>
            service.UpdateThemeAsync(MakeInput(UserB), "tdesktop", inputThemeB, null, "Hacked", null, null));
        forbidden.RpcError.Message.ShouldBe("THEME_INVALID");

        // Mismatched document MIME vs format throws THEME_MIME_INVALID.
        var mimeMismatch = await Should.ThrowAsync<RpcException>(() =>
            service.UpdateThemeAsync(MakeInput(UserA, UserAKey1), "ios", inputThemeA, null, null,
                new TInputDocument { Id = 6002, AccessHash = ExpectedHash(UserA, 6002, AccessHashType.Document), FileReference = Array.Empty<byte>() }, null));
        mimeMismatch.RpcError.Message.ShouldBe("THEME_MIME_INVALID");

        // Attach tdesktop document & rename.
        var updated = (TTheme)await service.UpdateThemeAsync(
            MakeInput(UserA, UserAKey1), "tdesktop", inputThemeA, slug: null, title: "Multi v2",
            document: new TInputDocument { Id = 6002, AccessHash = ExpectedHash(UserA, 6002, AccessHashType.Document), FileReference = Array.Empty<byte>() },
            settings: null);

        updated.Title.ShouldBe("Multi v2");
        updated.Document.ShouldBeOfType<TDocument>().Id.ShouldBe(6002);

        // Android format still serves 6001; tdesktop serves 6002.
        var androidCopy = (TTheme)await service.GetThemeAsync(MakeInput(UserB), "android", new TInputThemeSlug { Slug = "multi_platform" });
        androidCopy.Creator.ShouldBeFalse();
        androidCopy.Document.ShouldBeOfType<TDocument>().Id.ShouldBe(6001);
        androidCopy.InstallsCount.ShouldBe(2);

        var desktopCopy = (TTheme)await service.GetThemeAsync(MakeInput(UserA), "tdesktop", inputThemeA);
        desktopCopy.Creator.ShouldBeTrue();
        desktopCopy.Document.ShouldBeOfType<TDocument>().Id.ShouldBe(6002);

        // Verify updateTheme push reached User B (Creator=false, android doc) and User A's other sessions (Creator=true, excluding UserAKey1).
        var pushB = sender.PushFor(UserB);
        pushB.ExcludeAuthKeyId.ShouldBeNull();
        var themeForB = pushB.Update.Theme.ShouldBeOfType<TTheme>();
        themeForB.Creator.ShouldBeFalse();
        themeForB.Title.ShouldBe("Multi v2");
        themeForB.Document.ShouldBeOfType<TDocument>().Id.ShouldBe(6001);

        var pushA = sender.PushFor(UserA);
        pushA.ExcludeAuthKeyId.ShouldBe(UserAKey1);
        var themeForA = pushA.Update.Theme.ShouldBeOfType<TTheme>();
        themeForA.Creator.ShouldBeTrue();
        themeForA.Title.ShouldBe("Multi v2");
        themeForA.Document.ShouldBeOfType<TDocument>().Id.ShouldBe(6002);
    }

    [RequiresMongoDbFact]
    public async Task InstallTheme_supports_null_theme_for_builtin_base_theme_and_tracks_unique_installs_count()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var (service, _) = CreateService(mongo.Database);
        await SeedDocumentAsync(mongo.Database, 6101, 8101, "application/x-tgtheme-ios", "i.tgios-theme", UserA, "ios");

        var created = (TTheme)await service.CreateThemeAsync(MakeInput(UserA), "ios_theme_1", "iOS Theme",
            new TInputDocument { Id = 6101, AccessHash = ExpectedHash(UserA, 6101, AccessHashType.Document), FileReference = Array.Empty<byte>() }, null);
        var inputThemeA = new TInputTheme { Id = created.Id, AccessHash = ExpectedHash(UserA, created.Id, AccessHashType.Theme) };
        var inputThemeB = new TInputTheme { Id = created.Id, AccessHash = ExpectedHash(UserB, created.Id, AccessHashType.Theme) };

        // Same user installing in both day & night slots counts as 1 unique user.
        await service.InstallThemeAsync(MakeInput(UserA), dark: false, inputThemeA, "ios", null);
        await service.InstallThemeAsync(MakeInput(UserA), dark: true, inputThemeA, "ios", null);
        ((TTheme)await service.GetThemeAsync(MakeInput(UserA), "ios", inputThemeA)).InstallsCount.ShouldBe(1);

        // User B installs it -> 2 users.
        await service.InstallThemeAsync(MakeInput(UserB), dark: false, inputThemeB, "ios", null);
        ((TTheme)await service.GetThemeAsync(MakeInput(UserA), "ios", inputThemeA)).InstallsCount.ShouldBe(2);

        // User B switches back to built-in BaseThemeClassic (theme == null) -> must succeed and drop count to 1.
        var ok = await service.InstallThemeAsync(MakeInput(UserB), dark: false, inputTheme: null, format: "ios", baseTheme: new TBaseThemeClassic());
        ok.ShouldBeTrue();
        ((TTheme)await service.GetThemeAsync(MakeInput(UserA), "ios", inputThemeA)).InstallsCount.ShouldBe(1);
    }

    [RequiresMongoDbFact]
    public async Task SaveTheme_handles_legacy_id_shape_and_tombstones_default_themes()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var (service, _) = CreateService(mongo.Database);

        // Seed a default listed theme and a legacy user_themes row with a different _id shape.
        await mongo.Database.GetCollection<BsonDocument>("themes").InsertOneAsync(new BsonDocument
        {
            ["_id"] = "theme-900",
            ["ThemeId"] = 900L,
            ["AccessHash"] = 9900L,
            ["Slug"] = "default_classic",
            ["Title"] = "Default Classic",
            ["CreatorUserId"] = 0L,
            ["IsDefault"] = true,
            ["Listed"] = true,
            ["ForChat"] = false,
            ["InstallsCount"] = 0
        });

        await mongo.Database.GetCollection<BsonDocument>("user_themes").InsertOneAsync(new BsonDocument
        {
            ["_id"] = $"user-theme-{UserA}-900",
            ["UserId"] = UserA,
            ["ThemeId"] = 900L,
            ["InstalledAt"] = 100L
        });

        var inputThemeA = new TInputTheme { Id = 900L, AccessHash = ExpectedHash(UserA, 900L, AccessHashType.Theme) };

        // Re-saving must not crash on immutable _id.
        (await service.SaveThemeAsync(MakeInput(UserA), inputThemeA, unsave: false)).ShouldBeTrue();
        ((TThemes)await service.GetThemesAsync(UserA, "android", 0)).Themes.Count.ShouldBe(1);

        // Unsaving a default/listed theme creates a tombstone so it does not reappear.
        (await service.SaveThemeAsync(MakeInput(UserA), inputThemeA, unsave: true)).ShouldBeTrue();
        ((TThemes)await service.GetThemesAsync(UserA, "android", 0)).Themes.Count.ShouldBe(0);

        // Another user still sees the default theme.
        ((TThemes)await service.GetThemesAsync(UserB, "android", 0)).Themes.Count.ShouldBe(1);

        // Unknown slug on getTheme throws THEME_SLUG_INVALID; wrong access hash throws THEME_INVALID.
        var badSlug = await Should.ThrowAsync<RpcException>(() =>
            service.GetThemeAsync(MakeInput(UserA), "android", new TInputThemeSlug { Slug = "nonexistent_slug" }));
        badSlug.RpcError.Message.ShouldBe("THEME_SLUG_INVALID");

        var badHash = await Should.ThrowAsync<RpcException>(() =>
            service.GetThemeAsync(MakeInput(UserA), "android", new TInputTheme { Id = 900L, AccessHash = 12345L }));
        badHash.RpcError.Message.ShouldBe("THEME_INVALID");
    }

    private static (CloudThemeService Service, RecordingThemeSender Sender) CreateService(IMongoDatabase db)
    {
        var fileRefMock = new Mock<IFileReferenceHelper>();
        fileRefMock.Setup(f => f.Create(It.IsAny<AccessHashType>(), It.IsAny<long>()))
            .Returns((AccessHashType _, long id) => BitConverter.GetBytes(id));

        var accessHashMock = new Mock<IAccessHashHelper2>();
        accessHashMock.Setup(a => a.IsAccessHashValidAsync(
                It.IsAny<IRequestWithAccessHashKeyId>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<AccessHashType?>()))
            .Returns((IRequestWithAccessHashKeyId req, long id, long hash, AccessHashType? type) =>
                ValueTask.FromResult(type.HasValue && hash == ExpectedHash(req.UserId, id, type.Value)));

        var wpCatalog = new WallPaperCatalog(db, fileRefMock.Object, NullLogger<WallPaperCatalog>.Instance);
        var sender = new RecordingThemeSender();

        var service = new CloudThemeService(
            db, wpCatalog, fileRefMock.Object, accessHashMock.Object, sender, NullLogger<CloudThemeService>.Instance);
        return (service, sender);
    }

    private static IRequestInput MakeInput(long userId, long permAuthKeyId = 200)
    {
        var mock = new Mock<IRequestInput>();
        mock.SetupGet(x => x.UserId).Returns(userId);
        mock.SetupGet(x => x.Layer).Returns(222);
        mock.SetupGet(x => x.AuthKeyId).Returns(100);
        mock.SetupGet(x => x.PermAuthKeyId).Returns(permAuthKeyId);
        mock.SetupGet(x => x.AccessHashKeyId).Returns(userId + 77);
        mock.SetupGet(x => x.RequestId).Returns(Guid.NewGuid());
        return mock.Object;
    }

    private sealed class RecordingThemeSender : IObjectMessageSender
    {
        private readonly List<(long UserId, TUpdateTheme Update, long? ExcludeAuthKeyId)> _pushes = [];

        public (TUpdateTheme Update, long? ExcludeAuthKeyId) PushFor(long userId)
        {
            var match = _pushes.Single(p => p.UserId == userId);
            return (match.Update, match.ExcludeAuthKeyId);
        }

        public Task PushMessageToPeerAsync<TData>(Peer peer, TData data, long? excludeAuthKeyId = null,
            long? excludeUserId = null, long? onlySendToUserId = null, long? onlySendToThisAuthKeyId = null,
            int pts = 0, int? qts = null, long globalSeqNo = 0, PushData? pushData = null,
            List<long>? excludeUserIds = null) where TData : IObject
        {
            var updates = (TUpdates)(object)data!;
            _pushes.Add((peer.PeerId, (TUpdateTheme)updates.Updates.Single(), excludeAuthKeyId));
            return Task.CompletedTask;
        }

        public Task PushSessionMessageToAuthKeyIdAsync<TData>(long authKeyId, TData data, int pts = 0, int? qts = null,
            long globalSeqNo = 0) where TData : IObject => throw new NotSupportedException();

        public Task SendFileDataToPeerAsync<TData>(RequestInfo requestInfo, TData data) where TData : IObject =>
            throw new NotSupportedException();

        public Task SendMessageToPeerAsync<TData>(RequestInfo requestInfo, TData data) where TData : IObject =>
            throw new NotSupportedException();

        public Task SendRpcMessageToClientAsync<TData>(RequestInfo requestInfo, TData data, int pts = 0)
            where TData : IObject => throw new NotSupportedException();

        public Task SendRpcMessageToClientAsync<TData>(string connectionId, long tempAuthKeyId, long sessionId,
            long reqMsgId, TData data, int pts = 0, long permAuthKeyId = 0) where TData : IObject =>
            throw new NotSupportedException();

        public Task SendRpcMessageToClientAsync<TData>(RequestInfo requestInfo, TData data, long authKeyId,
            long permAuthKeyId, long userId, int pts = 0) where TData : IObject => throw new NotSupportedException();
    }

    private static async Task SeedDocumentAsync(
        IMongoDatabase db,
        long docId,
        long accessHash,
        string mime,
        string fileName,
        long userId,
        string format)
    {
        await db.GetCollection<BsonDocument>("eventflow-documentreadmodel").InsertOneAsync(new BsonDocument
        {
            ["_id"] = $"documentreadmodel-{docId}",
            ["DocumentId"] = docId,
            ["AccessHash"] = accessHash,
            ["Date"] = 1700000000,
            ["MimeType"] = mime,
            ["Size"] = 1234L,
            ["Name"] = fileName,
            ["DcId"] = 1
        });

        await db.GetCollection<BsonDocument>("theme_uploads").InsertOneAsync(new BsonDocument
        {
            ["_id"] = $"theme-upload-{docId}",
            ["DocumentId"] = docId,
            ["AccessHash"] = accessHash,
            ["UserId"] = userId,
            ["Format"] = format,
            ["MimeType"] = mime,
            ["FileName"] = fileName,
            ["Size"] = 1234L,
            ["Date"] = 1700000000,
            ["DcId"] = 1
        });
    }

    private static async Task SeedWallPaperAsync(IMongoDatabase db, long wallPaperId, string slug, long docId)
    {
        await db.GetCollection<BsonDocument>("eventflow-documentreadmodel").InsertOneAsync(new BsonDocument
        {
            ["_id"] = $"documentreadmodel-{docId}",
            ["DocumentId"] = docId,
            ["AccessHash"] = docId + 10,
            ["Date"] = 1700000000,
            ["MimeType"] = "application/x-tgwallpattern",
            ["Size"] = 2048L,
            ["DcId"] = 1
        });

        await db.GetCollection<BsonDocument>("wallpapers").InsertOneAsync(new BsonDocument
        {
            ["_id"] = $"wallpaper-{wallPaperId}",
            ["WallpaperId"] = wallPaperId,
            ["AccessHash"] = wallPaperId + 50,
            ["Slug"] = slug,
            ["DocumentId"] = docId,
            ["IsDefault"] = true,
            ["IsPattern"] = true,
            ["IsDark"] = false,
            ["Listed"] = true
        });
    }
}
