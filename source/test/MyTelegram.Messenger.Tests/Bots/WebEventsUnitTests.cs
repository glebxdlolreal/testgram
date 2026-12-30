using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Moq;
using MyTelegram.Abstractions;
using MyTelegram.Converters.Mappers.LatestLayer;
using MyTelegram.Core;
using MyTelegram.Domain.Shared;
using MyTelegram.Messenger.Handlers.LatestLayer.Bots;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Bots;
using MyTelegram.Services.Extensions;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Bots;

public class WebEventsUnitTests
{
    private const long BotId = 600000000501;
    private const long UserId = 2010501;
    private const string BotToken = "600000000501:AAH_test_secret_token_for_hmac";

    [Fact]
    public void WebAppInitDataBuilder_Signs_And_Encodes_Fields_With_WebAppData_Hmac()
    {
        var user = Mock.Of<IUserReadModel>(u =>
            u.UserId == UserId &&
            u.FirstName == "Alice" &&
            u.LastName == "Doe" &&
            u.UserName == "alicedoe" &&
            u.Premium == true);

        var initData = WebAppInitDataBuilder.BuildInitData(
            user,
            authDate: 1700000123,
            botToken: BotToken,
            queryId: 987654321,
            chatType: "private",
            chatInstance: "1234567890",
            startParam: "promo_42",
            allowsWriteToPm: true,
            languageCode: "ru");

        var parsed = ParseQuery(initData);
        parsed["auth_date"].ShouldBe("1700000123");
        parsed["query_id"].ShouldBe("987654321");
        parsed["chat_type"].ShouldBe("private");
        parsed["chat_instance"].ShouldBe("1234567890");
        parsed["start_param"].ShouldBe("promo_42");
        parsed.ShouldContainKey("hash");

        using var userDoc = JsonDocument.Parse(parsed["user"]);
        userDoc.RootElement.GetProperty("id").GetInt64().ShouldBe(UserId);
        userDoc.RootElement.GetProperty("first_name").GetString().ShouldBe("Alice");
        userDoc.RootElement.GetProperty("last_name").GetString().ShouldBe("Doe");
        userDoc.RootElement.GetProperty("username").GetString().ShouldBe("alicedoe");
        userDoc.RootElement.GetProperty("is_premium").GetBoolean().ShouldBeTrue();
        userDoc.RootElement.GetProperty("allows_write_to_pm").GetBoolean().ShouldBeTrue();
        userDoc.RootElement.GetProperty("language_code").GetString().ShouldBe("ru");

        // Independent HMAC-SHA256 verification per https://corefork.telegram.org/bots/webapps#validating-data-received-via-the-mini-app
        var checkString = string.Join("\n", parsed
            .Where(kv => kv.Key != "hash")
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => $"{kv.Key}={kv.Value}"));
        var secretKey = HMACSHA256.HashData(Encoding.UTF8.GetBytes("WebAppData"), Encoding.UTF8.GetBytes(BotToken));
        var expectedHash = Convert.ToHexStringLower(HMACSHA256.HashData(secretKey, Encoding.UTF8.GetBytes(checkString)));

        parsed["hash"].ShouldBe(expectedHash);
    }

    [Theory]
    [InlineData("https://app.example.com", "a=1&b=2", "https://app.example.com#tgWebAppData=a%3D1%26b%3D2")]
    [InlineData("https://app.example.com/path?x=9", "a=1", "https://app.example.com/path?x=9#tgWebAppData=a%3D1")]
    [InlineData("https://app.example.com/path#tab=home", "a=1", "https://app.example.com/path#tab=home&tgWebAppData=a%3D1")]
    [InlineData("https://app.example.com/#", "a=1", "https://app.example.com/#tgWebAppData=a%3D1")]
    public void AppendInitDataFragment_Preserves_Query_And_Existing_Fragment(string baseUrl, string initData, string expected)
    {
        WebAppInitDataBuilder.AppendInitDataFragment(baseUrl, initData).ShouldBe(expected);
    }

    [Fact]
    public void ValidateThemeParamsOrThrow_Accepts_Valid_Object_And_Rejects_Invalid_Json()
    {
        WebAppInitDataBuilder.ValidateThemeParamsOrThrow(null);
        WebAppInitDataBuilder.ValidateThemeParamsOrThrow(new TDataJSON { Data = "" });
        WebAppInitDataBuilder.ValidateThemeParamsOrThrow(new TDataJSON { Data = "{\"bg_color\":\"#ffffff\"}" });

        Should.Throw<RpcException>(() =>
                WebAppInitDataBuilder.ValidateThemeParamsOrThrow(new TDataJSON { Data = "not-json" }))
            .RpcError.Message.ShouldBe("THEME_PARAMS_INVALID");

        Should.Throw<RpcException>(() =>
                WebAppInitDataBuilder.ValidateThemeParamsOrThrow(new TDataJSON { Data = "[1,2,3]" }))
            .RpcError.Message.ShouldBe("THEME_PARAMS_INVALID");
    }

    [Fact]
    public void BuildRequestedContactPayload_Produces_Verifiable_Signed_Contact()
    {
        var payload = WebAppInitDataBuilder.BuildRequestedContactPayload(
            "+15551234567", "Alice", "Doe", UserId, 1700000999, BotToken);

        var parsed = ParseQuery(payload);
        parsed["auth_date"].ShouldBe("1700000999");
        parsed.ShouldContainKey("contact");
        parsed.ShouldContainKey("hash");

        using var contactDoc = JsonDocument.Parse(parsed["contact"]);
        contactDoc.RootElement.GetProperty("phone_number").GetString().ShouldBe("+15551234567");
        contactDoc.RootElement.GetProperty("first_name").GetString().ShouldBe("Alice");
        contactDoc.RootElement.GetProperty("last_name").GetString().ShouldBe("Doe");
        contactDoc.RootElement.GetProperty("user_id").GetInt64().ShouldBe(UserId);

        WebAppInitDataBuilder.ComputeHash(parsed, BotToken).ShouldBe(parsed["hash"]);
    }

    [Fact]
    public void AttachMenuBotStore_ComputeHash_Matches_Unsigned_VectorHashHelper_With_Large_Ids()
    {
        var store = new AttachMenuBotStore(Mock.Of<MongoDB.Driver.IMongoDatabase>());
        // Large bot IDs that trigger sign-bit arithmetic differences when using signed >> 32.
        var botIds = new[] { 600000000001L, 600000000999L, 7999999999999L };

        store.ComputeHash(botIds).ShouldBe(VectorHashHelper.ComputeHash(botIds));
    }

    [Fact]
    public void MessageServiceMapper_ForViewer_Strips_SentMe_Payloads_For_Outgoing_Sender()
    {
        var mapper = new MessageServiceMapper();

        var webViewOut = new MessageItem(
            new Peer(PeerType.User, UserId),
            new Peer(PeerType.User, BotId),
            new Peer(PeerType.User, UserId),
            UserId,
            10,
            string.Empty,
            1700000000,
            1,
            IsOut: true,
            SendMessageType: SendMessageType.MessageService,
            MessageType: MessageType.Text,
            MessageSubType: MessageSubType.Normal,
            MessageAction: new TMessageActionWebViewDataSentMe { Text = "Order", Data = "{\"secret\":1}" });

        var mappedUserView = mapper.Map(webViewOut);
        mappedUserView.Action.ShouldBeOfType<TMessageActionWebViewDataSent>().Text.ShouldBe("Order");

        var webViewIn = webViewOut with { IsOut = false };
        var mappedBotView = mapper.Map(webViewIn);
        var botAction = mappedBotView.Action.ShouldBeOfType<TMessageActionWebViewDataSentMe>();
        botAction.Text.ShouldBe("Order");
        botAction.Data.ShouldBe("{\"secret\":1}");

        var requestedPeerOut = webViewOut with
        {
            MessageAction = new TMessageActionRequestedPeerSentMe
            {
                ButtonId = 7,
                Peers = new TVector<IRequestedPeer>(
                    new TRequestedPeerUser { UserId = 42, FirstName = "Bob", Username = "bob" },
                    new TRequestedPeerChannel { ChannelId = 1001, Title = "News" })
            }
        };

        var userRequestedAction = mapper.Map(requestedPeerOut).Action.ShouldBeOfType<TMessageActionRequestedPeer>();
        userRequestedAction.ButtonId.ShouldBe(7);
        userRequestedAction.Peers.Count.ShouldBe(2);
        userRequestedAction.Peers[0].ShouldBeOfType<TPeerUser>().UserId.ShouldBe(42);
        userRequestedAction.Peers[1].ShouldBeOfType<TPeerChannel>().ChannelId.ShouldBe(1001);

        var botRequestedAction = mapper.Map(requestedPeerOut with { IsOut = false }).Action
            .ShouldBeOfType<TMessageActionRequestedPeerSentMe>();
        botRequestedAction.ButtonId.ShouldBe(7);
        botRequestedAction.Peers[0].ShouldBeOfType<TRequestedPeerUser>().FirstName.ShouldBe("Bob");
    }

    [Theory]
    [InlineData("report.pdf", "https://cdn.example.com/files/report.pdf", true)]
    [InlineData("отчёт 2026.xlsx", "https://example.com/dl?id=1", true)]
    [InlineData("report.pdf", "http://cdn.example.com/files/report.pdf", false)]
    [InlineData("report.pdf", "javascript:alert(1)", false)]
    [InlineData("report.pdf", "file:///etc/passwd", false)]
    [InlineData("../evil.sh", "https://example.com/a", false)]
    [InlineData("dir/evil.sh", "https://example.com/a", false)]
    [InlineData("dir\\evil.sh", "https://example.com/a", false)]
    [InlineData(".", "https://example.com/a", false)]
    [InlineData("..", "https://example.com/a", false)]
    [InlineData("", "https://example.com/a", false)]
    [InlineData("bad\0name.txt", "https://example.com/a", false)]
    public void CheckDownloadFileParams_Validates_Url_And_FileName(string fileName, string url, bool expected)
    {
        CheckDownloadFileParamsHandler.IsValidDownloadParams(fileName, url).ShouldBe(expected);
    }

    [Fact]
    public void CheckDownloadFileParams_Rejects_Oversized_FileName_And_Url()
    {
        CheckDownloadFileParamsHandler.IsValidDownloadParams(new string('a', 256), "https://example.com/a").ShouldBeFalse();
        CheckDownloadFileParamsHandler.IsValidDownloadParams("ok.bin", "https://example.com/" + new string('x', 33000)).ShouldBeFalse();
    }

    [Fact]
    public async Task CheckDownloadFileParamsHandler_Rejects_NonBot()
    {
        var writeAccess = new Mock<IBotWriteAccessService>();
        writeAccess.Setup(s => s.ResolveValidBotAsync(It.IsAny<IRequestInput>(), It.IsAny<IInputUser>()))
            .ThrowsAsync(new RpcException(RpcErrors.RpcErrors400.BotInvalid));

        var handler = new CheckDownloadFileParamsHandler(writeAccess.Object);
        var ex = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(CreateInput(UserId), new RequestCheckDownloadFileParams
            {
                Bot = new TInputUser { UserId = 999, AccessHash = 0 },
                FileName = "ok.txt",
                Url = "https://example.com/ok.txt"
            }));
        ex.RpcError.Message.ShouldBe("BOT_INVALID");
    }

    [Theory]
    [InlineData("https://t.me/oauth?startapp=tok_abc123", UrlAuthService.OAuthLinkKind.Valid, "tok_abc123")]
    [InlineData("https://telegram.me/oauth?startapp=tok_2", UrlAuthService.OAuthLinkKind.Valid, "tok_2")]
    [InlineData("tg://oauth?token=tok_3", UrlAuthService.OAuthLinkKind.Valid, "tok_3")]
    [InlineData("tg://resolve?domain=oauth&startapp=tok_4", UrlAuthService.OAuthLinkKind.Valid, "tok_4")]
    [InlineData("tg://oauth?token=", UrlAuthService.OAuthLinkKind.Invalid, "")]
    [InlineData("https://t.me/oauth", UrlAuthService.OAuthLinkKind.Invalid, "")]
    [InlineData("tg://resolve?domain=oauth", UrlAuthService.OAuthLinkKind.Invalid, "")]
    [InlineData("https://example.com/login", UrlAuthService.OAuthLinkKind.NotOAuth, "")]
    public void UrlAuthService_Parses_All_OAuth_DeepLink_Formats(string url, UrlAuthService.OAuthLinkKind expectedKind, string expectedToken)
    {
        UrlAuthService.TryExtractOAuthToken(url, out var token).ShouldBe(expectedKind);
        token.ShouldBe(expectedToken);
    }

    [Theory]
    [InlineData("https://example.com/login#section", "id=1&hash=abc", "https://example.com/login?id=1&hash=abc#section")]
    [InlineData("https://example.com/login?next=/home#top", "id=1", "https://example.com/login?next=/home&id=1#top")]
    [InlineData("https://example.com/login", "id=1", "https://example.com/login?id=1")]
    public void UrlAuthService_AppendQueryParameters_Inserts_Before_Fragment(string url, string query, string expected)
    {
        UrlAuthService.AppendQueryParameters(url, query).ShouldBe(expected);
    }

    [Fact]
    public void AppConfigHelper_Emits_WhitelistedBots_And_AgeVerification_Correctly()
    {
        var defaultConfig = (TJsonObject)new AppConfigHelper().GetAppConfig();
        var defaultMap = defaultConfig.Value.OfType<TJsonObjectValue>().ToDictionary(p => p.Key, p => p.Value);

        defaultMap.ShouldContainKey("whitelisted_bots");
        defaultMap["whitelisted_bots"].ShouldBeOfType<TJsonArray>().Value.Count.ShouldBe(0);
        defaultMap["need_age_video_verification"].ShouldBeOfType<TJsonBool>().Value.ShouldBeFalse();
        // Per TDLib AgeVerificationParameters.cpp:24, companion keys MUST NOT be emitted when false.
        defaultMap.ShouldNotContainKey("verify_age_bot_username");
        defaultMap.ShouldNotContainKey("verify_age_country");
        defaultMap.ShouldNotContainKey("verify_age_min");

        var customConfig = new TJsonObject { Value = new TVector<IJSONObjectValue>(defaultConfig.Value) };
        AppConfigHelper.ApplyWebAppsConfig(customConfig, new WebAppsConfig
        {
            WhitelistedBotIds = [BotId],
            NeedAgeVideoVerification = true,
            VerifyAgeBotUsername = "verify_age_bot",
            VerifyAgeCountry = "GB",
            VerifyAgeMin = 18
        });

        var customMap = customConfig.Value.OfType<TJsonObjectValue>().ToDictionary(p => p.Key, p => p.Value);

        customMap["whitelisted_bots"].ShouldBeOfType<TJsonArray>().Value
            .OfType<TJsonNumber>().Select(n => (long)n.Value).ShouldBe([BotId]);
        customMap["need_age_video_verification"].ShouldBeOfType<TJsonBool>().Value.ShouldBeTrue();
        customMap["verify_age_bot_username"].ShouldBeOfType<TJsonString>().Value.ShouldBe("verify_age_bot");
        customMap["verify_age_country"].ShouldBeOfType<TJsonString>().Value.ShouldBe("GB");
        ((int)customMap["verify_age_min"].ShouldBeOfType<TJsonNumber>().Value).ShouldBe(18);
    }

    private static Dictionary<string, string> ParseQuery(string qs)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in qs.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = part.IndexOf('=');
            var key = Uri.UnescapeDataString(part[..idx]);
            var val = Uri.UnescapeDataString(part[(idx + 1)..]);
            dict[key] = val;
        }

        return dict;
    }

    private static RequestInput CreateInput(long userId) => new(
        "conn-1", ConnectionType.Generic, Guid.NewGuid(), 1, 100, 10, userId, 111, 222, 224,
        DateTimeOffset.UtcNow.ToUnixTimeSeconds(), DeviceType.Desktop, "127.0.0.1", 0, 0);
}
