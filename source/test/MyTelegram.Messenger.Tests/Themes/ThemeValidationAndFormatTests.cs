using MongoDB.Bson;
using MyTelegram.Converters.Requests.LayerN.Messages;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.Themes;
using MyTelegram.Schema;
using MyTelegram.Schema.Account;
using MyTelegram.Schema.Messages;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Themes;

public class ThemeValidationAndFormatTests
{
    [Theory]
    [InlineData("android", "android")]
    [InlineData("IOS", "ios")]
    [InlineData("macos", "macos")]
    [InlineData("tdesktop", "tdesktop")]
    [InlineData("android_x", "android_x")]
    [InlineData("unigram", "unigram")]
    [InlineData("custom-client_1", "custom-client_1")]
    public void Valid_formats_normalize_to_lowercase(string input, string expected)
    {
        ThemeFormatHelper.NormalizeFormatOrThrow(input).ShouldBe(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad/format")]
    [InlineData("bad format")]
    [InlineData("android!")]
    public void Invalid_formats_throw_THEME_FORMAT_INVALID(string input)
    {
        var ex = Should.Throw<RpcException>(() => ThemeFormatHelper.NormalizeFormatOrThrow(input));
        ex.RpcError.Message.ShouldBe("THEME_FORMAT_INVALID");
    }

    [Theory]
    [InlineData("application/x-tgtheme-android", "android")]
    [InlineData("application/x-tgtheme-ios", "ios")]
    [InlineData("application/x-tgtheme-macos", "macos")]
    [InlineData("application/x-tgtheme-tdesktop", "tdesktop")]
    [InlineData("application/x-tgtheme-android_x", "android_x")]
    [InlineData("application/x-tgtheme-unigram", "unigram")]
    public void Valid_theme_mime_types_extract_format(string mime, string expected)
    {
        ThemeFormatHelper.ExtractFormatFromMimeOrThrow(mime).ShouldBe(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("text/plain")]
    [InlineData("application/x-tgtheme-")]
    [InlineData("application/x-tgtheme-bad/fmt")]
    [InlineData("image/jpeg")]
    public void Invalid_theme_mime_types_throw_THEME_MIME_INVALID(string mime)
    {
        var ex = Should.Throw<RpcException>(() => ThemeFormatHelper.ExtractFormatFromMimeOrThrow(mime));
        ex.RpcError.Message.ShouldBe("THEME_MIME_INVALID");
    }

    [Theory]
    [InlineData("theme.attheme", "android", "theme.attheme")]
    [InlineData("theme.tgios-theme", "ios", "theme.tgios-theme")]
    [InlineData("theme.palette", "macos", "theme.palette")]
    [InlineData("My Theme.tdesktop-theme", "tdesktop", "My Theme.tdesktop-theme")]
    [InlineData("colors.tdesktop-palette", "tdesktop", "colors.tdesktop-palette")]
    [InlineData("Black White.tgx-theme", "android_x", "Black White.tgx-theme")]
    [InlineData("", "android", "theme.attheme")]
    [InlineData("", "tdesktop", "theme.tdesktop-theme")]
    public void Client_theme_filenames_are_accepted_and_defaulted(string fileName, string format, string expected)
    {
        ThemeFormatHelper.NormalizeFileNameOrThrow(fileName, null, format).ShouldBe(expected);
    }

    [Theory]
    [InlineData("../evil.attheme")]
    [InlineData("dir/theme.attheme")]
    [InlineData("dir\\theme.attheme")]
    public void Unsafe_theme_filenames_throw_THEME_FILE_INVALID(string fileName)
    {
        var ex = Should.Throw<RpcException>(() => ThemeFormatHelper.NormalizeFileNameOrThrow(fileName, null, "android"));
        ex.RpcError.Message.ShouldBe("THEME_FILE_INVALID");
    }

    [Theory]
    [InlineData("valid_slug_1")]
    [InlineData("MyTheme-2026")]
    [InlineData("abcde")]
    public void Valid_slugs_pass_validation(string slug)
    {
        ThemeFormatHelper.ValidateSlugOrThrow(slug).ShouldBe(slug);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ab")]
    [InlineData("has space")]
    [InlineData("кириллица")]
    [InlineData("bad/slug")]
    public void Invalid_slugs_throw_THEME_SLUG_INVALID(string slug)
    {
        var ex = Should.Throw<RpcException>(() => ThemeFormatHelper.ValidateSlugOrThrow(slug));
        ex.RpcError.Message.ShouldBe("THEME_SLUG_INVALID");
    }

    [Fact]
    public void Random_slug_is_always_valid()
    {
        for (var i = 0; i < 20; i++)
        {
            var slug = ThemeFormatHelper.GenerateRandomSlug();
            ThemeFormatHelper.IsValidSlug(slug).ShouldBeTrue();
            slug.Length.ShouldBe(16);
        }
    }

    [Fact]
    public void All_five_base_themes_round_trip()
    {
        IBaseTheme[] themes =
        [
            new TBaseThemeClassic(),
            new TBaseThemeDay(),
            new TBaseThemeNight(),
            new TBaseThemeTinted(),
            new TBaseThemeArctic()
        ];

        foreach (var theme in themes)
        {
            var name = ThemeFormatHelper.BaseThemeToName(theme);
            ThemeFormatHelper.NameToBaseTheme(name).GetType().ShouldBe(theme.GetType());
        }

        ThemeFormatHelper.IsDarkBaseTheme(new TBaseThemeClassic()).ShouldBeFalse();
        ThemeFormatHelper.IsDarkBaseTheme(new TBaseThemeDay()).ShouldBeFalse();
        ThemeFormatHelper.IsDarkBaseTheme(new TBaseThemeArctic()).ShouldBeFalse();
        ThemeFormatHelper.IsDarkBaseTheme(new TBaseThemeNight()).ShouldBeTrue();
        ThemeFormatHelper.IsDarkBaseTheme(new TBaseThemeTinted()).ShouldBeTrue();
    }

    [Fact]
    public void BotMethodPolicy_forbids_all_theme_methods_for_bots_and_allows_users()
    {
        var botUserId = MyTelegramConsts.BotUserInitId + 42;
        var regularUserId = 2_000_001L;

        IObject[] requests =
        [
            new RequestUploadTheme(),
            new RequestCreateTheme(),
            new MyTelegram.Schema.Account.LayerN.RequestCreateTheme(),
            new RequestUpdateTheme(),
            new RequestSaveTheme(),
            new RequestInstallTheme(),
            new MyTelegram.Schema.Account.LayerN.RequestInstallTheme(),
            new RequestGetTheme(),
            new MyTelegram.Schema.Account.LayerN.RequestGetTheme(),
            new RequestGetThemes(),
            new RequestGetChatThemes(),
            new RequestGetUniqueGiftChatThemes(),
            new RequestSetChatTheme(),
            new MyTelegram.Schema.Messages.LayerN.RequestSetChatTheme()
        ];

        foreach (var req in requests)
        {
            BotMethodPolicy.IsForbiddenForBot(botUserId, req).ShouldBeTrue(req.GetType().FullName);
            BotMethodPolicy.IsForbiddenForBot(regularUserId, req).ShouldBeFalse(req.GetType().FullName);
        }
    }

    [Fact]
    public void LayerN_setChatTheme_converter_maps_empty_and_emoji()
    {
        var converter = new SetChatThemeConverter();
        var peer = new TInputPeerUser { UserId = 42, AccessHash = 99 };

        var emptyConverted = converter.ToLatestLayerData(null!, new MyTelegram.Schema.Messages.LayerN.RequestSetChatTheme
        {
            Peer = peer,
            Emoticon = ""
        });
        emptyConverted.Peer.ShouldBe(peer);
        emptyConverted.Theme.ShouldBeOfType<TInputChatThemeEmpty>();

        var emojiConverted = converter.ToLatestLayerData(null!, new MyTelegram.Schema.Messages.LayerN.RequestSetChatTheme
        {
            Peer = peer,
            Emoticon = "🏠"
        });
        emojiConverted.Theme.ShouldBeOfType<TInputChatTheme>().Emoticon.ShouldBe("🏠");
    }

    [Fact]
    public void StarGiftThemeHelper_generates_backdrop_fallback_when_theme_available_without_explicit_settings()
    {
        var unique = new UniqueStarGiftDocument
        {
            UniqueId = 10,
            GiftId = 20,
            Title = "Test Gift",
            Slug = "TestGift-1",
            Num = 1,
            ThemeAvailable = true,
            Attributes =
            [
                new UniqueGiftAttribute
                {
                    Type = "backdrop",
                    Name = "Azure",
                    CenterColor = 0x3390EC,
                    EdgeColor = 0x1A5276
                }
            ]
        };

        var settings = StarGiftThemeHelper.LoadThemeSettings(unique, giftType: null);
        settings.ShouldNotBeNull();
        settings.Count.ShouldBe(2);
        StarGiftThemeHelper.HasLightAndDark(settings).ShouldBeTrue();
    }

    [Fact]
    public void UniqueStarGiftHelper_ToTl_populates_ThemeAvailable_and_ThemePeer_unless_burned()
    {
        var doc = new UniqueStarGiftDocument
        {
            UniqueId = 101,
            GiftId = 500,
            Title = "Crystal",
            Slug = "Crystal-1",
            Num = 1,
            OwnerUserId = 2_000_001,
            ThemeAvailable = true,
            ThemePeerType = (int)PeerType.User,
            ThemePeerId = 2_000_002,
            Attributes = []
        };

        var active = UniqueStarGiftHelper.ToTl(doc);
        active.ThemeAvailable.ShouldBeTrue();
        active.ThemePeer.ShouldBeOfType<TPeerUser>().UserId.ShouldBe(2_000_002);

        doc.Burned = true;
        var burned = UniqueStarGiftHelper.ToTl(doc);
        burned.ThemePeer.ShouldBeNull();
    }
}
