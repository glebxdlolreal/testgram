using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using EventFlow.Queries;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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
        var service = new AiComposeTones(mongo.Database, config, Mock.Of<IUserAppService>(),
            Mock.Of<IUserConverterService>(), hashes);
        var owner = CreateRequestInput();
        var viewer = CreateRequestInput(PeerUserId, sessionKey: 3002);
        var created = (TAiComposeTone)await service.CreateAsync(owner, new RequestCreateTone { Title = "Calm", Prompt = "Keep it calm" });
        var ownerRef = new TInputAiComposeToneID { Id = created.Id, AccessHash = created.AccessHash };
        (await service.PromptAsync(owner, ownerRef)).ShouldBe("Keep it calm");
        await Should.ThrowAsync<RpcException>(() => service.PromptAsync(viewer, ownerRef));

        var shared = new TInputAiComposeToneSlug { Slug = created.Slug };
        await service.SaveAsync(viewer, shared, false);
        var saved = (TTones)await service.GetAsync(viewer, null, 0);
        var tone = saved.Tones.Single().ShouldBeOfType<TAiComposeTone>();
        tone.Prompt.ShouldBeNull();
        var viewerRef = new TInputAiComposeToneID { Id = tone.Id, AccessHash = tone.AccessHash };
        (await service.PromptAsync(viewer, viewerRef)).ShouldBe("Keep it calm");
        (await service.GetAsync(viewer, null, saved.Hash)).ShouldBeOfType<TTonesNotModified>();
    }

    private static IOptionsMonitor<AiOptions> OptionsOf(AiOptions value)
    {
        var mock = new Mock<IOptionsMonitor<AiOptions>>();
        mock.Setup(x => x.CurrentValue).Returns(value);
        return mock.Object;
    }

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
            service.ComposeAsync("hello", proofread: true, emojify: false, translateToLang: null, tone: null));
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
                "bold oldword tail",
                proofread: true,
                emojify: true,
                translateToLang: "en",
                tone: "formal"))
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
            root.GetProperty("emojify").GetBoolean().ShouldBeTrue();
            root.GetProperty("translate_to_lang").GetString().ShouldBe("en");
            root.GetProperty("tone").GetString().ShouldBe("formal");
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
            service1.ComposeAsync("hello", true, false, null, null));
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
        ex2.RpcError.Message.ShouldBe("AI_QUOTA_EXCEEDED");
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
        aiService.Setup(x => x.ComposeAsync("fix me", true, false, "en", "casual", It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);

        var handler = new ComposeMessageWithAIHandler(aiService.Object, Mock.Of<IAiComposeTones>());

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
            Tone = new TInputAiComposeToneDefault { Tone = "casual" }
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

        var handler = new SummarizeTextHandler(
            queryProcessor.Object,
            new PeerHelper(),
            channelAppService.Object,
            aiService.Object);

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
        queryProcessor.Setup(x => x.ProcessAsync(It.IsAny<GetMessageByPeerIdAndMessageIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IMessageReadModel?)null);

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
        emptyMsg.SetupGet(x => x.Message).Returns("   ");
        queryProcessor.Setup(x => x.ProcessAsync(It.IsAny<GetMessageByPeerIdAndMessageIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(emptyMsg.Object);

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
        privateMsg.SetupGet(x => x.Message).Returns("Detailed quarterly report text");

        queryProcessor.Setup(x => x.ProcessAsync(
                It.Is<GetMessageByPeerIdAndMessageIdQuery>(q => q.OwnerPeerId == CallerUserId && q.MessageId == 42),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(privateMsg.Object);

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

        var res = (await service1.ComposeAsync("raw", proofread: false, emojify: false, null, "friendly"))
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
        msg.SetupGet(x => x.Message).Returns(string.Empty);
        msg.SetupGet(x => x.EncryptedData).Returns(encryptedPayload);

        queryProcessor.Setup(x => x.ProcessAsync(
                It.Is<GetMessageByPeerIdAndMessageIdQuery>(q => q.OwnerPeerId == CallerUserId && q.MessageId == 77),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(msg.Object);

        converterService.Setup(x => x.DecryptMessage(CallerUserId, 77, It.IsAny<ReadOnlyMemory<byte>?>()))
            .Returns("Decrypted saved message text");

        var expectedSummary = new TTextWithEntities { Text = "Краткое резюме", Entities = [] };
        aiService.Setup(x => x.SummarizeAsync("Decrypted saved message text", "ru", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedSummary);

        var handler = new SummarizeTextHandler(
            queryProcessor.Object,
            new PeerHelper(),
            channelAppService.Object,
            aiService.Object,
            accessHashHelper: null,
            messageConverterService: converterService.Object);

        var raw = await handler.HandleAsync(CreateRequestInput(), new RequestSummarizeText
        {
            Peer = new TInputPeerSelf(),
            Id = 77,
            ToLang = "ru"
        });

        var result = Unwrap<TTextWithEntities>(raw);
        result.Text.ShouldBe("Краткое резюме");
        converterService.Verify(x => x.DecryptMessage(CallerUserId, 77, It.IsAny<ReadOnlyMemory<byte>?>()), Times.Once);
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
