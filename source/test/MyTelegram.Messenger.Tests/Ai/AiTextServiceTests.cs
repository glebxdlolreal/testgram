using MyTelegram.Messenger.Services.Translation;
using MyTelegram.Messenger.Services;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using EventFlow.Queries;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram.Core;
using MyTelegram.Messenger.Converters.ConverterServices;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Schema.AiCompose;
using MyTelegram.Queries;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;
using MyTelegram.Schema.Extensions;
using MyTelegram.Schema.Messages;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Tests.Ai;

public sealed class AiTextServiceTests
{
    private const long CallerUserId = 1001;
    private const long PeerUserId = 2002;
    private const long ChannelId = 1_000_000_001L;

    [Fact]
    public void GlobalCatalogOnlyIncludesKnownTelegramDefaultsInClientOrder()
    {
        using var styles = JsonDocument.Parse("""
            {
                "zen": {"source":"telegram","name":"Zen","emoji_id":1},
                "shared": {"source":"telegram","name":"Shared","emoji_id":2},
                "short": {"source":"custom","name":"Custom","emoji_id":3},
                "formal": {"source":"telegram","name":"Formal","emoji_id":4}
            }
            """);
        AiToneCatalog.Read(styles.RootElement).Select(t => t.Tone).ShouldBe(["formal", "zen"]);
    }

    [RequiresMongoDbFact]
    public async Task SavedToneIdRoundTripsWithTheViewersAccessHash()
    {
        using var mongo = EmbeddedMongoServer.Start();
        using var config = new AppConfigHelper();
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["App:AccessHashSecretKey"] = "test-tone-hash-secret"
        }).Build();
        var hashes = new AccessHashHelper2(settings, Mock.Of<IPeerHelper>());
        var ai = new Mock<IAiTextService>();
        ai.Setup(x => x.GetDefaultTonesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([new TAiComposeToneDefault { Tone = "formal", Title = "Formal", EmojiId = AiToneCatalog.DefaultIcon }]);
        var service = new AiComposeTones(mongo.Database, config, Mock.Of<IUserAppService>(),
            Mock.Of<IUserConverterService>(), hashes, ai.Object, Mock.Of<ITranslationCache>(), Mock.Of<IObjectMessageSender>());
        var owner = CreateRequestInput();
        var viewer = CreateRequestInput(PeerUserId, sessionKey: 3002);
        var created = (TAiComposeTone)await service.CreateAsync(owner, new RequestCreateTone { Title = "Calm", Prompt = "Keep it calm" });
        var ownerRef = new TInputAiComposeToneID { Id = created.Id, AccessHash = created.AccessHash };
        (await service.PromptAsync(owner, ownerRef)).ShouldBe("Keep it calm");
        created.EmojiId.ShouldBe(AiToneCatalog.DefaultIcon);
        (await Should.ThrowAsync<RpcException>(() => service.SaveAsync(owner, ownerRef, false))).RpcError.Message.ShouldBe("AICOMPOSE_TONE_CREATOR");
        (await Should.ThrowAsync<RpcException>(() => service.UpdateAsync(owner, new RequestUpdateTone { Tone = ownerRef, Title = "Calm" }))).RpcError.Message.ShouldBe("AICOMPOSE_CHANGES_EMPTY");
        await Should.ThrowAsync<RpcException>(() => service.PromptAsync(viewer, ownerRef));

        var initial = (TTones)await service.GetAsync(viewer, null, 0);
        initial.Tones.OfType<TAiComposeTone>().ShouldBeEmpty();
        var shared = new TInputAiComposeToneSlug { Slug = created.Slug };
        await service.CreateAsync(owner, new RequestCreateTone { Title = "Private", Prompt = "Not shared" });
        (await service.GetAsync(viewer, null, initial.Hash)).ShouldBeOfType<TTonesNotModified>();
        await service.SaveAsync(viewer, shared, false);
        var saved = (TTones)await service.GetAsync(viewer, null, 0);
        saved.Tones.OfType<TAiComposeToneDefault>().Single().Tone.ShouldBe("formal");
        var tone = saved.Tones.OfType<TAiComposeTone>().Single();
        tone.Id.ShouldBe(created.Id);
        tone.InstallsCount.ShouldBe(1);
        tone.Prompt.ShouldBeNull();
        var viewerRef = new TInputAiComposeToneID { Id = tone.Id, AccessHash = tone.AccessHash };
        (await service.PromptAsync(viewer, viewerRef)).ShouldBe("Keep it calm");
        (await service.GetAsync(viewer, null, saved.Hash)).ShouldBeOfType<TTonesNotModified>();
        await service.SaveAsync(viewer, viewerRef, true);
        (await service.GetAsync(viewer, null, initial.Hash)).ShouldBeOfType<TTonesNotModified>();

        // A copied owner record is not an explicit save (an Id-only reference).
        var accounts = mongo.Database.GetCollection<BsonDocument>("ai_compose_tones");
        var misplaced = await accounts.Find(new BsonDocument("_id", owner.UserId)).SingleAsync();
        misplaced["_id"] = viewer.UserId;
        await accounts.ReplaceOneAsync(new BsonDocument("_id", viewer.UserId), misplaced);
        (await service.GetAsync(viewer, null, initial.Hash)).ShouldBeOfType<TTonesNotModified>();
    }

    private static IOptionsMonitor<AiOptions> OptionsOf(AiOptions value)
    {
        var mock = new Mock<IOptionsMonitor<AiOptions>>();
        mock.Setup(x => x.CurrentValue).Returns(value);
        return mock.Object;
    }

    private static TTextWithEntities Text(string value) => new() { Text = value, Entities = [] };

    private static T Unwrap<T>(IObject? result) => (T)(result is TRpcResult rpc ? rpc.Result : result!);

    private static IRequestInput CreateRequestInput(long userId = CallerUserId, long sessionKey = 2001)
    {
        var mock = new Mock<IRequestInput>(MockBehavior.Loose);
        mock.SetupGet(x => x.UserId).Returns(userId);
        mock.SetupGet(x => x.AuthKeyId).Returns(sessionKey);
        mock.SetupGet(x => x.PermAuthKeyId).Returns(sessionKey);
        mock.SetupGet(x => x.AccessHashKeyId).Returns(sessionKey);
        mock.SetupGet(x => x.Layer).Returns(237);
        mock.SetupGet(x => x.RequestId).Returns(Guid.NewGuid());
        return mock.Object;
    }

    [Fact]
    public async Task ComposeAsync_WhenDisabled_ThrowsFeatureDisabledWithoutHttpCall()
    {
        var called = false;
        var handler = new DelegateHttpMessageHandler((req, ct) =>
        {
            called = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var service = new AiTextService(
            OptionsOf(new AiOptions { Enabled = false, ApiKey = "test-key" }),
            NullLogger<AiTextService>.Instance,
            handler);

        service.IsEnabled.ShouldBeFalse();
        var ex = await Should.ThrowAsync<RpcException>(() =>
            service.ComposeAsync(Text("hello"), new AiEdit(true, false, null, null, null)));
        ex.RpcError.ErrorCode.ShouldBe(400);
        ex.RpcError.Message.ShouldBe("FEATURE_DISABLED");
        called.ShouldBeFalse();
    }

    [Fact]
    public async Task SummarizeAsync_WhenApiKeyEmpty_ThrowsFeatureDisabledWithoutHttpCall()
    {
        var called = false;
        var handler = new DelegateHttpMessageHandler((req, ct) =>
        {
            called = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var service = new AiTextService(
            OptionsOf(new AiOptions { Enabled = true, ApiKey = "   ", BaseUrl = "https://sosun.xie.su" }),
            NullLogger<AiTextService>.Instance,
            handler);

        service.IsEnabled.ShouldBeFalse();
        var ex = await Should.ThrowAsync<RpcException>(() =>
            service.SummarizeAsync("Some long text to summarize.", toLang: "en", tone: null));
        ex.RpcError.ErrorCode.ShouldBe(400);
        ex.RpcError.Message.ShouldBe("FEATURE_DISABLED");
        called.ShouldBeFalse();
    }

    [Fact]
    public async Task ComposeAsync_SendsExpectedSosunRequest_AndParsesEntitiesAndDiffs()
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;

        // Build a result string with room for every entity type tested below.
        const string resultText =
            "Bold Ital Undl Strk Code Pre Link Spoil Quote ExpQ Emoj @usr #tag $USD /cmd https://a.co a@b.co +1234 4111 Ment Date";
        const string diffText = "Bold new oldword tail";

        var responseJson = JsonSerializer.Serialize(new
        {
            status = "ok",
            result = resultText,
            entities = new object[]
            {
                new { type = "bold", offset = resultText.IndexOf("Bold", StringComparison.Ordinal), length = 4 },
                new { type = "italic", offset = resultText.IndexOf("Ital", StringComparison.Ordinal), length = 4 },
                new { type = "underline", offset = resultText.IndexOf("Undl", StringComparison.Ordinal), length = 4 },
                new { type = "strike", offset = resultText.IndexOf("Strk", StringComparison.Ordinal), length = 4 },
                new { type = "code", offset = resultText.IndexOf("Code", StringComparison.Ordinal), length = 4 },
                new { type = "pre", offset = resultText.IndexOf("Pre", StringComparison.Ordinal), length = 3, language = "csharp" },
                new { type = "text_url", offset = resultText.IndexOf("Link", StringComparison.Ordinal), length = 4, url = "https://example.org" },
                new { type = "spoiler", offset = resultText.IndexOf("Spoil", StringComparison.Ordinal), length = 5 },
                new { type = "blockquote", offset = resultText.IndexOf("Quote", StringComparison.Ordinal), length = 5, collapsed = false },
                new { type = "expandable_blockquote", offset = resultText.IndexOf("ExpQ", StringComparison.Ordinal), length = 4 },
                new { type = "custom_emoji", offset = resultText.IndexOf("Emoj", StringComparison.Ordinal), length = 4, document_id = 543210987654321L },
                new { type = "mention", offset = resultText.IndexOf("@usr", StringComparison.Ordinal), length = 4 },
                new { type = "hashtag", offset = resultText.IndexOf("#tag", StringComparison.Ordinal), length = 4 },
                new { type = "cashtag", offset = resultText.IndexOf("$USD", StringComparison.Ordinal), length = 4 },
                new { type = "bot_command", offset = resultText.IndexOf("/cmd", StringComparison.Ordinal), length = 4 },
                new { type = "url", offset = resultText.IndexOf("https://a.co", StringComparison.Ordinal), length = 12 },
                new { type = "email", offset = resultText.IndexOf("a@b.co", StringComparison.Ordinal), length = 6 },
                new { type = "phone", offset = resultText.IndexOf("+1234", StringComparison.Ordinal), length = 5 },
                new { type = "bank_card", offset = resultText.IndexOf("4111", StringComparison.Ordinal), length = 4 },
                new { type = "text_mention", offset = resultText.IndexOf("Ment", StringComparison.Ordinal), length = 4, user_id = 7777L },
                new { type = "formatted_date", offset = resultText.IndexOf("Date", StringComparison.Ordinal), length = 4, date = 1700000000, short_date = true },
                // Out-of-bounds entity should be silently skipped
                new { type = "bold", offset = 9999, length = 5 }
            },
            diff_text = diffText,
            diff_entities = new object[]
            {
                new { type = "diff_replace", offset = 0, length = 4, old_text = "bold" },
                new { type = "diff_insert", offset = 5, length = 3 },
                new { type = "diff_delete", offset = 9, length = 7 }
            }
        });

        var handler = new DelegateHttpMessageHandler(async (req, ct) =>
        {
            capturedRequest = req;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });

        var service = new AiTextService(
            OptionsOf(new AiOptions
            {
                Enabled = true,
                BaseUrl = "https://sosun.xie.su/",
                ApiKey = "unit-test-token-value",
                TimeoutSeconds = 15
            }),
            NullLogger<AiTextService>.Instance,
            handler);

        var composed = (await service.ComposeAsync(
                Text("bold oldword tail"), new AiEdit(true, false, null, null, null)))
            .ShouldBeOfType<TComposedMessageWithAI>();

        capturedRequest.ShouldNotBeNull();
        capturedRequest.Method.ShouldBe(HttpMethod.Post);
        capturedRequest.RequestUri!.AbsoluteUri.ShouldBe("https://sosun.xie.su/api/compose");
        capturedRequest.Headers.Authorization!.Scheme.ShouldBe("Bearer");
        capturedRequest.Headers.Authorization.Parameter.ShouldBe("unit-test-token-value");

        using (var reqJson = JsonDocument.Parse(capturedBody!))
        {
            var root = reqJson.RootElement;
            root.GetProperty("text").GetString().ShouldBe("bold oldword tail");
            root.GetProperty("proofread").GetBoolean().ShouldBeTrue();
            root.GetProperty("emojify").GetBoolean().ShouldBeFalse();
            root.GetProperty("translate_to_lang").GetString().ShouldBeNull();
            root.GetProperty("tone").GetString().ShouldBeNull();
        }

        composed.ResultText.Text.ShouldBe(resultText);
        var ents = composed.ResultText.Entities;
        ents.Count.ShouldBe(21);
        ents.OfType<TMessageEntityBold>().ShouldHaveSingleItem();
        ents.OfType<TMessageEntityItalic>().ShouldHaveSingleItem();
        ents.OfType<TMessageEntityUnderline>().ShouldHaveSingleItem();
        ents.OfType<TMessageEntityStrike>().ShouldHaveSingleItem();
        ents.OfType<TMessageEntityCode>().ShouldHaveSingleItem();
        ents.OfType<TMessageEntityPre>().Single().Language.ShouldBe("csharp");
        ents.OfType<TMessageEntityTextUrl>().Single().Url.ShouldBe("https://example.org");
        ents.OfType<TMessageEntitySpoiler>().ShouldHaveSingleItem();
        ents.OfType<TMessageEntityBlockquote>().Count(b => !b.Collapsed).ShouldBe(1);
        ents.OfType<TMessageEntityBlockquote>().Count(b => b.Collapsed).ShouldBe(1);
        ents.OfType<TMessageEntityCustomEmoji>().Single().DocumentId.ShouldBe(543210987654321L);
        ents.OfType<TMessageEntityMention>().ShouldHaveSingleItem();
        ents.OfType<TMessageEntityHashtag>().ShouldHaveSingleItem();
        ents.OfType<TMessageEntityCashtag>().ShouldHaveSingleItem();
        ents.OfType<TMessageEntityBotCommand>().ShouldHaveSingleItem();
        ents.OfType<TMessageEntityUrl>().ShouldHaveSingleItem();
        ents.OfType<TMessageEntityEmail>().ShouldHaveSingleItem();
        ents.OfType<TMessageEntityPhone>().ShouldHaveSingleItem();
        ents.OfType<TMessageEntityBankCard>().ShouldHaveSingleItem();
        ents.OfType<TMessageEntityMentionName>().Single().UserId.ShouldBe(7777L);
        var fmtDate = ents.OfType<TMessageEntityFormattedDate>().Single();
        fmtDate.Date.ShouldBe(1700000000);
        fmtDate.ShortDate.ShouldBeTrue();

        composed.DiffText.ShouldNotBeNull();
        composed.DiffText!.Text.ShouldBe(diffText);
        composed.DiffText.Entities.Count.ShouldBe(3);
        var diffReplace = composed.DiffText.Entities[0].ShouldBeOfType<TMessageEntityDiffReplace>();
        diffReplace.Offset.ShouldBe(0);
        diffReplace.Length.ShouldBe(4);
        diffReplace.OldText.ShouldBe("bold");
        var diffInsert = composed.DiffText.Entities[1].ShouldBeOfType<TMessageEntityDiffInsert>();
        diffInsert.Offset.ShouldBe(5);
        diffInsert.Length.ShouldBe(3);
        var diffDelete = composed.DiffText.Entities[2].ShouldBeOfType<TMessageEntityDiffDelete>();
        diffDelete.Offset.ShouldBe(9);
        diffDelete.Length.ShouldBe(7);

        // Verify TL serialization round-trip works cleanly with all flags and Layer 224 diff entities.
        var wireBytes = composed.ToBytes()!;
        var wireMemory = new ReadOnlyMemory<byte>(wireBytes);
        var readBack = wireMemory.Read<IComposedMessageWithAI>()
            .ShouldBeOfType<TComposedMessageWithAI>();
        readBack.ResultText.Text.ShouldBe(resultText);
        readBack.DiffText!.Entities.Count.ShouldBe(3);
    }

    [Fact]
    public async Task SummarizeAsync_SendsExpectedSosunRequest_AndParsesSummaryAndEntities()
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;

        const string summaryJson = """
            {
              "status": "ok",
              "summary": "Key takeaway: shipped fast.",
              "entities": [
                { "type": "bold", "offset": 0, "length": 12 }
              ]
            }
            """;

        var handler = new DelegateHttpMessageHandler(async (req, ct) =>
        {
            capturedRequest = req;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(summaryJson, Encoding.UTF8, "application/json")
            };
        });

        var service = new AiTextService(
            OptionsOf(new AiOptions
            {
                Enabled = true,
                BaseUrl = "https://sosun.xie.su",
                ApiKey = "summarize-key"
            }),
            NullLogger<AiTextService>.Instance,
            handler);

        var summary = (await service.SummarizeAsync("Very long article body...", toLang: "ru", tone: "concise"))
            .ShouldBeOfType<TTextWithEntities>();

        capturedRequest!.Method.ShouldBe(HttpMethod.Post);
        capturedRequest.RequestUri!.AbsoluteUri.ShouldBe("https://sosun.xie.su/api/summarize");
        capturedRequest.Headers.Authorization!.Parameter.ShouldBe("summarize-key");

        using (var reqJson = JsonDocument.Parse(capturedBody!))
        {
            reqJson.RootElement.GetProperty("text").GetString().ShouldBe("Very long article body...");
            reqJson.RootElement.GetProperty("to_lang").GetString().ShouldBe("ru");
            reqJson.RootElement.GetProperty("tone").GetString().ShouldBe("concise");
        }

        summary.Text.ShouldBe("Key takeaway: shipped fast.");
        summary.Entities.ShouldHaveSingleItem().ShouldBeOfType<TMessageEntityBold>();
    }

    [Fact]
    public async Task Rich_editor_generates_from_a_single_use_prompt_without_source_text()
    {
        using var config = new AppConfigHelper();
        var quota = new Mock<IAiEditorQuota>();
        quota.Setup(x => x.RunAsync(It.IsAny<IRequestInput>(), It.IsAny<Func<Task<IComposedRichMessageWithAI>>>()))
            .Returns((IRequestInput _, Func<Task<IComposedRichMessageWithAI>> compose) => compose());
        var http = new DelegateHttpMessageHandler(async (req, ct) =>
        {
            req.RequestUri!.AbsolutePath.ShouldBe("/api/compose/rich");
            using var json = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
            var root = json.RootElement;
            root.GetProperty("single_use_prompt").GetString().ShouldBe("Explain <b> & HTML");
            root.GetProperty("content").GetString().ShouldBe("<p>Explain &lt;b&gt; &amp; HTML</p>");
            root.GetProperty("format").GetString().ShouldBe("html");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                """{"status":"ok","rich_message":{"blocks":[{"_":"types.PageBlockParagraph","text":{"_":"types.TextPlain","text":"Article"}}]}}""") };
        });
        var ai = new AiTextService(OptionsOf(new AiOptions { Enabled = true, ApiKey = "k" }), NullLogger<AiTextService>.Instance, http);
        var handler = new ComposeRichMessageWithAIHandler(ai, Mock.Of<IAiComposeTones>(), config,
            rich: null!, quota.Object);
        var response = Unwrap<IComposedRichMessageWithAI>(await handler.HandleAsync(CreateRequestInput(), new RequestComposeRichMessageWithAI
        {
            Tone = new TInputAiComposeToneSingleUse { CustomPrompt = "  Explain <b> & HTML  " }
        }));
        response.Result.Blocks.Single().ShouldBeOfType<TPageBlockParagraph>().Text.ShouldBeOfType<TTextPlain>().Text.ShouldBe("Article");
        quota.Verify(x => x.RunAsync(It.IsAny<IRequestInput>(), It.IsAny<Func<Task<IComposedRichMessageWithAI>>>()), Times.Once);
    }

    public static TheoryData<string?, string> InvalidArticlePrompts => new()
    {
        { null, "INPUT_TEXT_EMPTY" },
        { "   ", "INPUT_TEXT_EMPTY" },
        { new string('x', 1025), "INPUT_TEXT_TOO_LONG" }
    };

    [Theory]
    [MemberData(nameof(InvalidArticlePrompts))]
    public async Task Rich_editor_rejects_missing_or_invalid_prompt_before_quota(string? prompt, string error)
    {
        using var config = new AppConfigHelper();
        var quota = new Mock<IAiEditorQuota>(MockBehavior.Strict);
        var handler = new ComposeRichMessageWithAIHandler(Mock.Of<IAiTextService>(), Mock.Of<IAiComposeTones>(), config,
            rich: null!, quota.Object);
        var ex = await Should.ThrowAsync<RpcException>(() => handler.HandleAsync(CreateRequestInput(), new RequestComposeRichMessageWithAI
        {
            Tone = prompt == null ? null : new TInputAiComposeToneSingleUse { CustomPrompt = prompt }
        }));
        ex.RpcError.Message.ShouldBe(error);
        quota.Verify(x => x.RunAsync(It.IsAny<IRequestInput>(), It.IsAny<Func<Task<IComposedRichMessageWithAI>>>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ai_translation_uses_the_dedicated_endpoint_and_preserves_modifiers(bool rich)
    {
        var requests = 0;
        var handler = new DelegateHttpMessageHandler(async (req, ct) =>
        {
            requests++;
            req.RequestUri!.AbsolutePath.ShouldBe(rich ? "/api/translate/ai/rich" : "/api/translate/ai");
            using var json = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
            var root = json.RootElement;
            root.GetProperty("to_lang").GetString().ShouldBe("en");
            root.GetProperty("emojify").GetBoolean().ShouldBeTrue();
            root.GetProperty("proofread").GetBoolean().ShouldBeTrue();
            root.GetProperty("single_use_prompt").GetString().ShouldBe("Be brief");
            root.GetProperty(rich ? "content" : "text").GetString().ShouldBe("Salut");
            if (rich)
            {
                root.GetProperty("rtl").GetBoolean().ShouldBeTrue();
                root.GetProperty("noautolink").GetBoolean().ShouldBeTrue();
                root.GetProperty("format").GetString().ShouldBe("markdown");
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(rich
                ? """{"status":"ok","rich_message":{"blocks":[{"_":"types.PageBlockParagraph","text":{"_":"types.TextPlain","text":"Hello"}}]}}"""
                : """{"status":"ok","result":"Hello","entities":[]}""") };
        });
        var ai = new AiTextService(OptionsOf(new AiOptions { Enabled = true, ApiKey = "k" }), NullLogger<AiTextService>.Instance, handler);
        var edit = new AiEdit(true, true, "en", null, "Be brief");
        if (rich) (await ai.ComposeRichAsync("Salut", "markdown", true, true, edit)).Blocks.Count.ShouldBe(1);
        else (await ai.ComposeAsync(Text("Salut"), edit)).ResultText.Text.ShouldBe("Hello");
        requests.ShouldBe(1);
    }

    [Theory]
    [InlineData(400, "AICOMPOSE_TONE_INVALID", 400)]
    [InlineData(400, "INPUT_TEXT_TOO_LONG", 400)]
    [InlineData(403, "CHAT_WRITE_FORBIDDEN", 403)]
    [InlineData(429, "FLOOD_WAIT_14", 420)]
    [InlineData(502, "RPC_CALL_FAIL", 500)]
    public async Task Provider_errors_retain_the_MTProto_status_and_identifier_without_another_call(int http, string name, int code)
    {
        var sent = 0;
        var response = System.Text.Json.JsonSerializer.Serialize(new { status = "error", error = $"Telegram says: [{code} {name}] - {name} (caused by \"aicompose.GetToneExample\")", code = "TELEGRAM_RPC_ERROR" });
        var handler = new DelegateHttpMessageHandler((req, _) =>
        {
            req.Method.ShouldBe(HttpMethod.Get);
            req.RequestUri!.PathAndQuery.ShouldBe("/api/tones/viking/example?num=0");
            sent++;
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)http) { Content = new StringContent(response) });
        });
        var service = new AiTextService(OptionsOf(new AiOptions { Enabled = true, ApiKey = "k" }), NullLogger<AiTextService>.Instance, handler);
        var error = await Should.ThrowAsync<RpcException>(() => service.GetDefaultExampleAsync("viking", 0));
        error.RpcError.ShouldBe(new RpcError(code, name));
        sent.ShouldBe(1);
    }

    [Fact]
    public async Task ComposeAsync_HandlesNonOkStatusAndHttpErrorsHonestly()
    {
        var nonOkHandler = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"status":"error","error":"bad prompt"}""", Encoding.UTF8, "application/json")
            }));

        var service1 = new AiTextService(
            OptionsOf(new AiOptions { Enabled = true, ApiKey = "k" }),
            NullLogger<AiTextService>.Instance,
            nonOkHandler);

        var ex1 = await Should.ThrowAsync<RpcException>(() =>
            service1.ComposeAsync(Text("hello"), new AiEdit(true, false, null, null, null)));
        ex1.RpcError.Message.ShouldBe("AI_REQUEST_FAILED");

        var rateLimitedHandler = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"error":"rate limit"}""", Encoding.UTF8, "application/json")
            }));

        var service2 = new AiTextService(
            OptionsOf(new AiOptions { Enabled = true, ApiKey = "k" }),
            NullLogger<AiTextService>.Instance,
            rateLimitedHandler);

        var ex2 = await Should.ThrowAsync<RpcException>(() =>
            service2.SummarizeAsync("hello", null, null));
        ex2.RpcError.Message.ShouldBe("FLOOD_WAIT_1");
    }

    [Fact]
    public async Task ComposeMessageWithAIHandler_HasLatestLayerNamespace_ValidatesInput_AndDelegates()
    {
        typeof(ComposeMessageWithAIHandler).Namespace
            .ShouldBe("MyTelegram.Messenger.Handlers.LatestLayer.Messages");

        var aiService = new Mock<IAiTextService>();
        var expected = new TComposedMessageWithAI
        {
            ResultText = new TTextWithEntities { Text = "Fixed!", Entities = [] }
        };
        aiService.Setup(x => x.ComposeAsync(It.Is<ITextWithEntities>(t => t.Text == "fix me"), new AiEdit(true, false, "en", "formal", null), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);

        var quota = new Mock<IAiEditorQuota>();
        quota.Setup(x => x.RunAsync(It.IsAny<IRequestInput>(), It.IsAny<Func<Task<IComposedMessageWithAI>>>()))
            .Returns((IRequestInput _, Func<Task<IComposedMessageWithAI>> compose) => compose());
        using var config = new AppConfigHelper();
        var handler = new ComposeMessageWithAIHandler(aiService.Object, Mock.Of<IAiComposeTones>(), config, quota.Object);

        // Empty text throws INPUT_TEXT_EMPTY
        var emptyEx = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(CreateRequestInput(), new RequestComposeMessageWithAI
            {
                Text = new TTextWithEntities { Text = "   ", Entities = [] }
            }));
        emptyEx.RpcError.Message.ShouldBe("INPUT_TEXT_EMPTY");

        // Out-of-bounds entity throws ENTITY_BOUNDS_INVALID
        var boundsEx = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(CreateRequestInput(), new RequestComposeMessageWithAI
            {
                Text = new TTextWithEntities
                {
                    Text = "hi",
                    Entities = [new TMessageEntityBold { Offset = 0, Length = 99 }]
                }
            }));
        boundsEx.RpcError.Message.ShouldBe("ENTITY_BOUNDS_INVALID");

        var result = Unwrap<IComposedMessageWithAI>(await handler.HandleAsync(CreateRequestInput(), new RequestComposeMessageWithAI
        {
            Text = new TTextWithEntities { Text = "fix me", Entities = [] },
            Proofread = true,
            Emojify = false,
            TranslateToLang = "en",
            Tone = new TInputAiComposeToneDefault { Tone = "formal" }
        }));
        result.ShouldBeSameAs(expected);
    }

    [Fact]
    public async Task SummarizeTextHandler_ValidatesChannelAccessAndMessageExistence()
    {
        var queryProcessor = new Mock<IQueryProcessor>();
        var channelAppService = new Mock<IChannelAppService>();
        var aiService = new Mock<IAiTextService>();

        var privateChannel = new Mock<IChannelReadModel>();
        privateChannel.SetupGet(x => x.ChannelId).Returns(ChannelId);
        channelAppService.Setup(x => x.GetAsync((long?)ChannelId)).ReturnsAsync(privateChannel.Object);
        channelAppService.Setup(x => x.HasReadAccessAsync(CallerUserId, privateChannel.Object)).ReturnsAsync(false);

        var access = new AiMessageAccess(new PeerHelper(), Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>(), channelAppService.Object, queryProcessor.Object);
        var handler = new SummarizeTextHandler(access, aiService.Object, Mock.Of<IMessageConverterService>(),
            Mock.Of<IAppConfigHelper>(), Mock.Of<ITranslationCache>());

        // No read access to private channel -> CHANNEL_PRIVATE
        var deniedEx = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(CreateRequestInput(), new RequestSummarizeText
            {
                Peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 0 },
                Id = 10
            }));
        deniedEx.RpcError.Message.ShouldBe("CHANNEL_PRIVATE");

        // Grant read access, missing message -> MSG_ID_INVALID
        channelAppService.Setup(x => x.HasReadAccessAsync(CallerUserId, privateChannel.Object)).ReturnsAsync(true);
        queryProcessor.Setup(x => x.ProcessAsync(It.IsAny<GetMessagesByIdListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var missingEx = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(CreateRequestInput(), new RequestSummarizeText
            {
                Peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 0 },
                Id = 10
            }));
        missingEx.RpcError.Message.ShouldBe("MSG_ID_INVALID");

        // Empty message text -> MESSAGE_EMPTY
        var emptyMsg = new Mock<IMessageReadModel>();
        emptyMsg.SetupGet(x => x.ToPeerId).Returns(ChannelId);
        emptyMsg.SetupGet(x => x.OwnerPeerId).Returns(ChannelId);
        emptyMsg.SetupGet(x => x.ToPeerType).Returns(PeerType.Channel);
        emptyMsg.SetupGet(x => x.MessageId).Returns(10);
        emptyMsg.SetupGet(x => x.Message).Returns("   ");
        queryProcessor.Setup(x => x.ProcessAsync(It.IsAny<GetMessagesByIdListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([emptyMsg.Object]);

        var emptyMsgEx = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(CreateRequestInput(), new RequestSummarizeText
            {
                Peer = new TInputPeerChannel { ChannelId = ChannelId, AccessHash = 0 },
                Id = 10
            }));
        emptyMsgEx.RpcError.Message.ShouldBe("MESSAGE_EMPTY");

        // Valid private chat message -> queries ownerPeerId == CallerUserId and summarizes
        var privateMsg = new Mock<IMessageReadModel>();
        privateMsg.SetupGet(x => x.OwnerPeerId).Returns(CallerUserId);
        privateMsg.SetupGet(x => x.ToPeerId).Returns(PeerUserId);
        privateMsg.SetupGet(x => x.SenderPeerId).Returns(CallerUserId);
        privateMsg.SetupGet(x => x.ToPeerType).Returns(PeerType.User);
        privateMsg.SetupGet(x => x.MessageId).Returns(42);
        privateMsg.SetupGet(x => x.Message).Returns("Detailed quarterly report text");

        queryProcessor.Setup(x => x.ProcessAsync(
                It.Is<GetMessagesByIdListQuery>(q => q.MessageIdList.Contains(MyTelegram.Domain.Aggregates.Messaging.MessageId.Create(CallerUserId, 42, false).Value)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([privateMsg.Object]);

        var expectedSummary = new TTextWithEntities { Text = "Short report", Entities = [] };
        aiService.Setup(x => x.SummarizeAsync("Detailed quarterly report text", "en", "brief", It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedSummary);

        var summary = Unwrap<ITextWithEntities>(await handler.HandleAsync(CreateRequestInput(), new RequestSummarizeText
        {
            Peer = new TInputPeerUser { UserId = PeerUserId, AccessHash = 0 },
            Id = 42,
            ToLang = "en",
            Tone = "brief"
        }));
        summary.ShouldBeSameAs(expectedSummary);

        // Cross-dialog probe (requesting PeerUserId + 99 for a message belonging to PeerUserId) -> MSG_ID_INVALID
        var crossPeerEx = await Should.ThrowAsync<RpcException>(() =>
            handler.HandleAsync(CreateRequestInput(), new RequestSummarizeText
            {
                Peer = new TInputPeerUser { UserId = PeerUserId + 99, AccessHash = 0 },
                Id = 42
            }));
        crossPeerEx.RpcError.Message.ShouldBe("MSG_ID_INVALID");
    }

    [Fact]
    public async Task ComposeAsync_WithoutDiffText_LeavesDiffTextNullAndHandlesTimeout()
    {
        var noDiffHandler = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"status":"ok","result":"Clean output","entities":[]}""", Encoding.UTF8, "application/json")
            }));

        var service1 = new AiTextService(
            OptionsOf(new AiOptions { Enabled = true, ApiKey = "k" }),
            NullLogger<AiTextService>.Instance,
            noDiffHandler);

        var res = (await service1.ComposeAsync(Text("raw"), new AiEdit(false, false, null, "formal", null)))
            .ShouldBeOfType<TComposedMessageWithAI>();
        res.ResultText.Text.ShouldBe("Clean output");
        res.DiffText.ShouldBeNull();

        var bytes = res.ToBytes()!;
        var mem = new ReadOnlyMemory<byte>(bytes);
        var back = mem.Read<IComposedMessageWithAI>().ShouldBeOfType<TComposedMessageWithAI>();
        back.DiffText.ShouldBeNull();

        var slowHandler = new DelegateHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var service2 = new AiTextService(
            OptionsOf(new AiOptions { Enabled = true, ApiKey = "k", TimeoutSeconds = 1 }),
            NullLogger<AiTextService>.Instance,
            slowHandler);

        var timeoutEx = await Should.ThrowAsync<RpcException>(() =>
            service2.SummarizeAsync("slow input", null, null));
        timeoutEx.RpcError.Message.ShouldBe("AI_TIMEOUT");
    }

    [Fact]
    public async Task SummarizeTextHandler_DecryptsEncryptedMessageWhenPlaintextIsEmpty()
    {
        var queryProcessor = new Mock<IQueryProcessor>();
        var channelAppService = new Mock<IChannelAppService>();
        var aiService = new Mock<IAiTextService>();
        var converterService = new Mock<MyTelegram.Messenger.Converters.ConverterServices.IMessageConverterService>();

        var encryptedPayload = new byte[] { 1, 2, 3, 4 };
        var msg = new Mock<IMessageReadModel>();
        msg.SetupGet(x => x.OwnerPeerId).Returns(CallerUserId);
        msg.SetupGet(x => x.MessageId).Returns(77);
        msg.SetupGet(x => x.ToPeerId).Returns(CallerUserId);
        msg.SetupGet(x => x.SenderPeerId).Returns(CallerUserId);
        msg.SetupGet(x => x.ToPeerType).Returns(PeerType.User);
        msg.SetupGet(x => x.Message).Returns(string.Empty);
        msg.SetupGet(x => x.EncryptedData).Returns(encryptedPayload);

        queryProcessor.Setup(x => x.ProcessAsync(
                It.Is<GetMessagesByIdListQuery>(q => q.MessageIdList.Contains(MyTelegram.Domain.Aggregates.Messaging.MessageId.Create(CallerUserId, 77, false).Value)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([msg.Object]);

        var plaintext = "Decrypted saved message text";
        converterService.Setup(x => x.TryDecryptMessage(CallerUserId, 77, It.IsAny<ReadOnlyMemory<byte>?>(), out plaintext))
            .Returns(true);

        var expectedSummary = new TTextWithEntities { Text = "Краткое резюме", Entities = [] };
        aiService.Setup(x => x.SummarizeAsync("Decrypted saved message text", "ru", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedSummary);

        var access = new AiMessageAccess(new PeerHelper(), Mock.Of<IAccessHashHelper2>(),
            Mock.Of<IFromMessagePeerResolver>(), channelAppService.Object, queryProcessor.Object);
        var handler = new SummarizeTextHandler(access, aiService.Object, converterService.Object,
            Mock.Of<IAppConfigHelper>(), Mock.Of<ITranslationCache>());

        var raw = await handler.HandleAsync(CreateRequestInput(), new RequestSummarizeText
        {
            Peer = new TInputPeerSelf(),
            Id = 77,
            ToLang = "ru"
        });

        var result = Unwrap<TTextWithEntities>(raw);
        result.Text.ShouldBe("Краткое резюме");
        converterService.Verify(x => x.TryDecryptMessage(CallerUserId, 77, It.IsAny<ReadOnlyMemory<byte>?>(), out plaintext), Times.Once);
    }

    [Fact]
    public async Task FormattedEditPreservesLocalEmojiAndUtf16Diff()
    {
        var input = Text("😀 teh cat");
        input.Entities = [new TMessageEntityCustomEmoji { Offset = 0, Length = 2, DocumentId = 42 },
            new TMessageEntityBold { Offset = 3, Length = 3 }];
        var http = new DelegateHttpMessageHandler(async (request, ct) =>
        {
            request.RequestUri!.AbsolutePath.ShouldBe("/api/compose/rich");
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var html = payload.RootElement.GetProperty("content").GetString()!;
            var url = System.Text.RegularExpressions.Regex.Match(html, "href=\"([^\"]+)").Groups[1].Value;
            object Plain(string text) => new { _ = "types.TextPlain", text };
            var blocks = new[] { new { _ = "types.PageBlockParagraph", text = new { _ = "types.TextConcat", texts = new object[] {
                new { _ = "types.TextUrl", url, text = Plain("😀") }, Plain(" "),
                new { _ = "types.TextBold", text = new { _ = "types.TextDiff", text = JsonSerializer.Serialize(Plain("the")), old_text = JsonSerializer.Serialize(Plain("teh")) } }, Plain(" cat")
            } } } };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
                { status = "ok", rich_message = new { blocks } })) };
        });
        var service = new AiTextService(OptionsOf(new AiOptions { Enabled = true, ApiKey = "test" }), NullLogger<AiTextService>.Instance, http);
        var result = await service.ComposeAsync(input, new AiEdit(true, false, null, null, null));
        result.ResultText.Text.ShouldBe("😀 the cat");
        result.ResultText.Entities.OfType<TMessageEntityCustomEmoji>().Single().DocumentId.ShouldBe(42);
        result.ResultText.Entities.OfType<TMessageEntityBold>().Single().Offset.ShouldBe(3);
        result.DiffText!.Entities.OfType<TMessageEntityDiffReplace>().Single().OldText.ShouldBe("teh");
        (await service.ComposeAsync(input, new AiEdit(true, true, null, null, null))).DiffText.ShouldBeNull();
    }

    [Theory]
    [InlineData("The library will stay open later this week because students need more time to prepare for their examinations.", "en")]
    [InlineData("Сегодня мы встретились в библиотеке, чтобы обсудить планы на следующую неделю и подготовиться к экзаменам.", "ru")]
    public void SourceLanguageIsDetectedFromContent(string text, string language) =>
        SummaryLanguage.Detect(text).ShouldBe(language);

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
