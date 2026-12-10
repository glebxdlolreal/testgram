using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using EventFlow;
using EventFlow.Aggregates.ExecutionResults;
using EventFlow.Queries;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Moq;
using MyTelegram.Caching.Redis;
using MyTelegram.Core;
using MyTelegram.Domain.Aggregates.Photo;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Messenger.Services.VideoProcessing;
using MyTelegram.Messenger.Services.WebPages;
using MyTelegram.Messenger.Tests.Stats;
using MyTelegram.Queries;
using MyTelegram.Schema;
using MyTelegram.Schema.Extensions;
using MyTelegram.Schema.Messages;
using MyTelegram.Services.Services;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Tests.WebPages;

public sealed class WebPageScraperServiceTests
{
    private const long CallerUserId = 1001;
    private static readonly IPAddress PublicIp = IPAddress.Parse("93.184.216.34");

    private static IOptionsMonitor<WebPageOptions> OptionsOf(WebPageOptions value)
    {
        var mock = new Mock<IOptionsMonitor<WebPageOptions>>();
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

    private static byte[] CreateSamplePngBytes(int width = 500, int height = 300)
    {
        using var image = new Image<Rgba32>(width, height, new Rgba32(40, 120, 210));
        using var ms = new MemoryStream();
        image.SaveAsPng(ms);
        return ms.ToArray();
    }

    [Theory]
    [InlineData("0.0.0.0", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.255.255.254", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("192.168.1.10", true)]
    [InlineData("198.18.0.1", true)]
    [InlineData("224.0.0.1", true)]
    [InlineData("240.0.0.1", true)]
    [InlineData("255.255.255.255", true)]
    [InlineData("::", true)]
    [InlineData("::1", true)]
    [InlineData("fc00::1", true)]
    [InlineData("fd12:3456:789a::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("ff02::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("::ffff:169.254.169.254", true)]
    [InlineData("::ffff:10.0.0.5", true)]
    [InlineData("64:ff9b::127.0.0.1", true)]
    [InlineData("2001::1", true)]
    [InlineData("2002:0a00:0001::1", true)]
    [InlineData("93.184.216.34", false)]
    [InlineData("1.1.1.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("2606:2800:220:1:248:1893:25c8:1946", false)]
    [InlineData("::ffff:93.184.216.34", false)]
    public void SsrfGuard_ClassifiesBlockedAndPublicIpAddresses(string ipString, bool shouldBlock)
    {
        var ip = IPAddress.Parse(ipString);
        WebPageSsrfGuard.IsBlockedIpAddress(ip).ShouldBe(shouldBlock);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://example.com/file")]
    [InlineData("gopher://127.0.0.1:6379/_INFO")]
    [InlineData("javascript:alert(1)")]
    [InlineData("http://user:pass@example.com/")]
    [InlineData("http://localhost/admin")]
    [InlineData("http://sub.localhost/secret")]
    [InlineData("http://metadata.google.internal/computeMetadata/v1/")]
    public async Task Scraper_BlocksDangerousSchemesAndHostnamesWithoutHttpRequest(string url)
    {
        var httpCalls = 0;
        var handler = new DelegateHttpMessageHandler((_, _) =>
        {
            httpCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var service = new WebPageScraperService(
            mongoDatabase: null,
            OptionsOf(new WebPageOptions { Enabled = true, AllowPrivateIps = false }),
            NullLogger<WebPageScraperService>.Instance,
            storedFileStorage: null,
            fileReferenceHelper: null,
            commandBus: null,
            handler,
            (_, _) => Task.FromResult(new[] { PublicIp }));

        var page = await service.GetWebPageAsync(url);
        page.ShouldBeNull();
        httpCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Scraper_BlocksPrivateDnsAndRedirectToPrivateIp()
    {
        var requestedHosts = new List<string>();
        var handler = new DelegateHttpMessageHandler((req, _) =>
        {
            requestedHosts.Add(req.RequestUri!.Host);
            if (req.RequestUri.Host == "public.example.com")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("http://internal.example.com/secret");
                return Task.FromResult(redirect);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><title>Leaked</title></html>", Encoding.UTF8, "text/html")
            });
        });

        Task<IPAddress[]> DnsMock(string host, CancellationToken _) => Task.FromResult(host switch
        {
            "public.example.com" => new[] { PublicIp },
            "internal.example.com" => new[] { IPAddress.Parse("169.254.169.254") },
            "mixed.example.com" => new[] { PublicIp, IPAddress.Parse("10.0.0.8") },
            _ => new[] { IPAddress.Loopback }
        });

        var service = new WebPageScraperService(
            mongoDatabase: null,
            OptionsOf(new WebPageOptions { Enabled = true, AllowPrivateIps = false }),
            NullLogger<WebPageScraperService>.Instance,
            storedFileStorage: null,
            fileReferenceHelper: null,
            commandBus: null,
            handler,
            DnsMock);

        // Redirect from public host to internal metadata IP must be blocked before fetching internal host.
        (await service.GetWebPageAsync("https://public.example.com/start")).ShouldBeNull();
        requestedHosts.ShouldBe(["public.example.com"]);

        // Host with mixed public + private A records must be blocked with zero HTTP calls.
        requestedHosts.Clear();
        (await service.GetWebPageAsync("https://mixed.example.com/")).ShouldBeNull();
        requestedHosts.ShouldBeEmpty();
    }

    [Fact]
    public async Task Scraper_EnforcesMaxBodyBytesOnStreamedResponse()
    {
        var oversizedHtml = "<html><head><title>Big</title></head><body>" + new string('a', 4096) + "</body></html>";
        var handler = new DelegateHttpMessageHandler((_, _) =>
        {
            // StreamContent without Content-Length header tests the streaming byte limit.
            var ms = new MemoryStream(Encoding.UTF8.GetBytes(oversizedHtml));
            var content = new StreamContent(ms);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/html");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });

        var service = new WebPageScraperService(
            mongoDatabase: null,
            OptionsOf(new WebPageOptions { Enabled = true, MaxBodyBytes = 1024 }),
            NullLogger<WebPageScraperService>.Instance,
            storedFileStorage: null,
            fileReferenceHelper: null,
            commandBus: null,
            handler,
            (_, _) => Task.FromResult(new[] { PublicIp }));

        var result = await service.GetWebPageAsync("https://example.com/huge");
        result.ShouldBeNull();
    }

    [Fact]
    public async Task Scraper_ParsesOpenGraphInstantViewAndStoresPreviewPhoto()
    {
        var sampleImage = CreateSamplePngBytes(600, 400);
        const string html = """
            <!doctype html>
            <html>
            <head>
              <meta property="og:title" content="Deep Dive &amp; Guide" />
              <meta property="og:description" content="Complete engineering walkthrough." />
              <meta property="og:site_name" content="Example Blog" />
              <meta property="og:type" content="article" />
              <meta property="og:url" content="https://example.com/posts/deep-dive" />
              <meta property="og:image" content="https://cdn.example.com/cover.png" />
              <meta name="author" content="Ada Lovelace" />
            </head>
            <body>
              <article>
                <h1>Deep Dive &amp; Guide</h1>
                <h2>Why architecture matters</h2>
                <h3>Section One</h3>
                <p>Hello <b>bold</b>, <i>italic</i>, <code>inline()</code> and <a href="/docs">docs link</a>.</p>
                <blockquote>A wise quote about reliability.</blockquote>
                <pre><code class="language-csharp">var x = 1 &lt; 2;</code></pre>
                <ul>
                  <li>First item</li>
                  <li>Second <strong>item</strong></li>
                </ul>
                <hr />
                <h2>Appendix Section</h2>
                <p>Closing paragraph.</p>
              </article>
            </body>
            </html>
            """;

        var handler = new DelegateHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsoluteUri == "https://cdn.example.com/cover.png")
            {
                var imgResp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(sampleImage)
                };
                imgResp.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                return Task.FromResult(imgResp);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(html, Encoding.UTF8, "text/html")
            });
        });

        var uploadedKeys = new List<(long FileId, string? Suffix)>();
        var storedFileStorage = new Mock<IStoredFileStorage>();
        storedFileStorage
            .Setup(x => x.UploadFileAsync(It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .Callback<long, string, CancellationToken, string?>((id, _, _, suffix) => uploadedKeys.Add((id, suffix)))
            .Returns(Task.CompletedTask);

        var fileRefHelper = new Mock<IFileReferenceHelper>();
        fileRefHelper.Setup(x => x.Create(AccessHashType.Photo, It.IsAny<long>()))
            .Returns(new byte[] { 1, 2, 3, 4 });

        var commandBus = new Mock<ICommandBus>();
        commandBus.Setup(x => x.PublishAsync(It.IsAny<CreatePhotoCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IExecutionResult>());

        var service = new WebPageScraperService(
            mongoDatabase: null,
            OptionsOf(new WebPageOptions { Enabled = true }),
            NullLogger<WebPageScraperService>.Instance,
            storedFileStorage.Object,
            fileRefHelper.Object,
            commandBus.Object,
            handler,
            (_, _) => Task.FromResult(new[] { PublicIp }));

        var webPage = (await service.GetWebPageAsync("https://example.com/posts/deep-dive?ref=1", userId: CallerUserId))
            .ShouldBeOfType<Schema.TWebPage>();

        webPage.Id.ShouldBeGreaterThan(0);
        webPage.Hash.ShouldNotBe(0);
        webPage.Url.ShouldBe("https://example.com/posts/deep-dive");
        webPage.DisplayUrl.ShouldBe("example.com/posts/deep-dive");
        webPage.SiteName.ShouldBe("Example Blog");
        webPage.Title.ShouldBe("Deep Dive & Guide");
        webPage.Description.ShouldBe("Complete engineering walkthrough.");
        webPage.Author.ShouldBe("Ada Lovelace");
        webPage.Type.ShouldBe("article");
        webPage.HasLargeMedia.ShouldBeTrue();

        var photo = webPage.Photo.ShouldBeOfType<TPhoto>();
        photo.Id.ShouldBeGreaterThan(0);
        photo.FileReference.ToArray().ShouldBe(new byte[] { 1, 2, 3, 4 });
        photo.Sizes.OfType<TPhotoStrippedSize>().ShouldHaveSingleItem();
        photo.Sizes.OfType<TPhotoSize>().ShouldContain(s => s.Type == "m");
        photo.Sizes.OfType<TPhotoSize>().ShouldContain(s => s.Type == "x");
        uploadedKeys.ShouldContain(k => k.FileId == photo.Id && k.Suffix == null);
        uploadedKeys.ShouldContain(k => k.FileId == photo.Id && k.Suffix == "m");
        commandBus.Verify(x => x.PublishAsync(It.IsAny<CreatePhotoCommand>(), It.IsAny<CancellationToken>()), Times.Once);

        var cachedPage = webPage.CachedPage.ShouldBeOfType<TPage>();
        cachedPage.V2.ShouldBeTrue();
        cachedPage.Url.ShouldBe("https://example.com/posts/deep-dive");
        cachedPage.Photos.OfType<TPhoto>().ShouldContain(p => p.Id == photo.Id);
        cachedPage.Documents.ShouldNotBeNull();

        cachedPage.Blocks.OfType<TPageBlockTitle>().ShouldNotBeEmpty();
        cachedPage.Blocks.OfType<TPageBlockSubtitle>().ShouldNotBeEmpty();
        cachedPage.Blocks.OfType<TPageBlockHeader>().ShouldNotBeEmpty();
        cachedPage.Blocks.OfType<TPageBlockSubheader>().ShouldNotBeEmpty();
        cachedPage.Blocks.OfType<TPageBlockPhoto>().Single().PhotoId.ShouldBe(photo.Id);
        cachedPage.Blocks.OfType<TPageBlockParagraph>().Count().ShouldBeGreaterThanOrEqualTo(2);
        cachedPage.Blocks.OfType<TPageBlockBlockquote>().ShouldHaveSingleItem();
        var pre = cachedPage.Blocks.OfType<TPageBlockPreformatted>().ShouldHaveSingleItem();
        pre.Language.ShouldBe("csharp");
        ((TTextPlain)pre.Text).Text.ShouldBe("var x = 1 < 2;");
        cachedPage.Blocks.OfType<TPageBlockList>().Single().Items.Count.ShouldBe(2);
        cachedPage.Blocks.OfType<TPageBlockDivider>().ShouldHaveSingleItem();

        // Ensure complete TL binary round-trip succeeds without missing required fields or mismatched flags.
        var wireBytes = webPage.ToBytes()!;
        var wireMemory = new ReadOnlyMemory<byte>(wireBytes);
        var roundTripped = wireMemory.Read<MyTelegram.Schema.IWebPage>().ShouldBeOfType<Schema.TWebPage>();
        roundTripped.Title.ShouldBe("Deep Dive & Guide");
        roundTripped.CachedPage.ShouldBeOfType<TPage>().Blocks.Count.ShouldBe(cachedPage.Blocks.Count);
    }

    [Fact]
    public async Task Scraper_CachesInMongoDb_AndReturnsWebPageNotModifiedOnMatchingHash()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var httpCalls = 0;
        const string html = """
            <html>
            <head>
              <meta name="twitter:title" content="Twitter Fallback Title" />
              <meta name="twitter:description" content="Twitter card description" />
              <link rel="canonical" href="https://example.com/canonical" />
            </head>
            <body><main><p>Main content body paragraph.</p></main></body>
            </html>
            """;

        var handler = new DelegateHttpMessageHandler((_, _) =>
        {
            httpCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(html, Encoding.UTF8, "text/html")
            });
        });

        var service = new WebPageScraperService(
            mongo.Database,
            OptionsOf(new WebPageOptions { Enabled = true, CacheSeconds = 3600 }),
            NullLogger<WebPageScraperService>.Instance,
            storedFileStorage: null,
            fileReferenceHelper: null,
            commandBus: null,
            handler,
            (_, _) => Task.FromResult(new[] { PublicIp }));

        var first = (await service.GetWebPageAsync("https://example.com/page"))
            .ShouldBeOfType<Schema.TWebPage>();
        httpCalls.ShouldBe(1);
        first.Title.ShouldBe("Twitter Fallback Title");
        first.Description.ShouldBe("Twitter card description");
        first.Url.ShouldBe("https://example.com/canonical");
        first.Hash.ShouldNotBe(0);

        // Second fetch with hash=0 hits MongoDB cache (no second HTTP request).
        var second = (await service.GetWebPageAsync("https://example.com/page", hash: 0))
            .ShouldBeOfType<Schema.TWebPage>();
        httpCalls.ShouldBe(1);
        second.Hash.ShouldBe(first.Hash);
        second.Id.ShouldBe(first.Id);

        // Third fetch with matching non-zero hash returns TWebPageNotModified.
        var notModified = await service.GetWebPageAsync("https://example.com/page", hash: first.Hash);
        notModified.ShouldBeOfType<TWebPageNotModified>();
        httpCalls.ShouldBe(1);
    }

    [Fact]
    public async Task GetWebPageHandler_And_GetWebPagePreviewHandler_WireScraperCorrectly()
    {
        var scraper = new Mock<IWebPageScraperService>();
        scraper.Setup(x => x.NormalizeUrl("https://example.com/a")).Returns("https://example.com/a");
        scraper.Setup(x => x.NormalizeUrl("not-a-valid-scheme:foo")).Returns((string?)null);
        scraper.Setup(x => x.ExtractFirstUrl("Check https://example.com/a out", It.IsAny<IList<IMessageEntity>?>()))
            .Returns("https://example.com/a");
        scraper.Setup(x => x.ExtractFirstUrl("No links here", It.IsAny<IList<IMessageEntity>?>()))
            .Returns((string?)null);

        var expectedPage = new Schema.TWebPage
        {
            Id = 123,
            Url = "https://example.com/a",
            DisplayUrl = "example.com/a",
            Hash = 98765,
            Title = "Page A"
        };
        scraper.Setup(x => x.GetWebPageAsync("https://example.com/a", 0, CallerUserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedPage);
        scraper.Setup(x => x.GetWebPageAsync("https://example.com/a", 98765, CallerUserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TWebPageNotModified { CachedPageViews = 5 });

        var getWebPageHandler = new GetWebPageHandler(scraper.Object);

        // Invalid URL throws WC_CONVERT_URL_INVALID
        var invalidEx = await Should.ThrowAsync<RpcException>(() =>
            getWebPageHandler.HandleAsync(CreateRequestInput(), new RequestGetWebPage { Url = "not-a-valid-scheme:foo" }));
        invalidEx.RpcError.Message.ShouldBe("WC_CONVERT_URL_INVALID");

        // Valid URL returns TWebPage
        var pageRes = Unwrap<MyTelegram.Schema.Messages.TWebPage>(await getWebPageHandler.HandleAsync(CreateRequestInput(),
            new RequestGetWebPage { Url = "https://example.com/a", Hash = 0 }));
        pageRes.Webpage.ShouldBeSameAs(expectedPage);
        pageRes.Users.ShouldNotBeNull();
        pageRes.Chats.ShouldNotBeNull();

        // Matching hash returns TWebPageNotModified
        var notModRes = Unwrap<MyTelegram.Schema.Messages.TWebPage>(await getWebPageHandler.HandleAsync(CreateRequestInput(),
            new RequestGetWebPage { Url = "https://example.com/a", Hash = 98765 }));
        notModRes.Webpage.ShouldBeOfType<TWebPageNotModified>().CachedPageViews.ShouldBe(5);

        // Preview handler
        var previewHandler = new GetWebPagePreviewHandler(scraper.Object);

        var emptyEx = await Should.ThrowAsync<RpcException>(() =>
            previewHandler.HandleAsync(CreateRequestInput(), new RequestGetWebPagePreview { Message = "   " }));
        emptyEx.RpcError.Message.ShouldBe("MESSAGE_EMPTY");

        var badEntityEx = await Should.ThrowAsync<RpcException>(() =>
            previewHandler.HandleAsync(CreateRequestInput(), new RequestGetWebPagePreview
            {
                Message = "hi",
                Entities = [new TMessageEntityBold { Offset = 0, Length = 50 }]
            }));
        badEntityEx.RpcError.Message.ShouldBe("ENTITY_BOUNDS_INVALID");

        var noUrlRes = Unwrap<TWebPagePreview>(await previewHandler.HandleAsync(CreateRequestInput(),
            new RequestGetWebPagePreview { Message = "No links here" }));
        noUrlRes.Media.ShouldBeOfType<TMessageMediaEmpty>();

        var previewRes = Unwrap<TWebPagePreview>(await previewHandler.HandleAsync(CreateRequestInput(),
            new RequestGetWebPagePreview { Message = "Check https://example.com/a out" }));
        previewRes.Media.ShouldBeOfType<TMessageMediaWebPage>().Webpage.ShouldBeSameAs(expectedPage);
    }

    [Fact]
    public async Task MediaHelper_SaveMediaAsync_HandlesInputMediaWebPageFlagsAndOptional()
    {
        var scraper = new Mock<IWebPageScraperService>();
        scraper.Setup(x => x.NormalizeUrl("https://example.com/ok")).Returns("https://example.com/ok");
        scraper.Setup(x => x.NormalizeUrl("https://example.com/missing")).Returns("https://example.com/missing");
        scraper.Setup(x => x.NormalizeUrl("ftp://invalid")).Returns((string?)null);

        var scraped = new Schema.TWebPage
        {
            Id = 55,
            Url = "https://example.com/ok",
            DisplayUrl = "example.com/ok",
            Hash = 777,
            Title = "OK"
        };
        scraper.Setup(x => x.GetWebPageAsync("https://example.com/ok", 0, CallerUserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(scraped);
        scraper.Setup(x => x.GetWebPageAsync("https://example.com/missing", 0, CallerUserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((MyTelegram.Schema.IWebPage?)null);

        var mediaHelper = CreateMediaHelper(scraper.Object);

        // Success with ForceLargeMedia
        var media = (await mediaHelper.SaveMediaAsync(new TInputMediaWebPage
        {
            Url = "https://example.com/ok",
            ForceLargeMedia = true,
            Optional = false
        }, CallerUserId)).ShouldBeOfType<TMessageMediaWebPage>();
        media.ForceLargeMedia.ShouldBeTrue();
        media.ForceSmallMedia.ShouldBeFalse();
        media.Manual.ShouldBeTrue();
        media.Webpage.ShouldBeSameAs(scraped);

        // Unavailable with Optional=true -> TMessageMediaEmpty
        var optionalEmpty = await mediaHelper.SaveMediaAsync(new TInputMediaWebPage
        {
            Url = "https://example.com/missing",
            Optional = true
        }, CallerUserId);
        optionalEmpty.ShouldBeOfType<TMessageMediaEmpty>();

        // Unavailable with Optional=false -> WEBPAGE_NOT_FOUND
        var notFoundEx = await Should.ThrowAsync<RpcException>(() =>
            mediaHelper.SaveMediaAsync(new TInputMediaWebPage
            {
                Url = "https://example.com/missing",
                Optional = false
            }, CallerUserId));
        notFoundEx.RpcError.Message.ShouldBe("WEBPAGE_NOT_FOUND");

        // Invalid URL with Optional=false -> WEBPAGE_URL_INVALID
        var invalidUrlEx = await Should.ThrowAsync<RpcException>(() =>
            mediaHelper.SaveMediaAsync(new TInputMediaWebPage
            {
                Url = "ftp://invalid",
                Optional = false
            }, CallerUserId));
        invalidUrlEx.RpcError.Message.ShouldBe("WEBPAGE_URL_INVALID");
    }

    [Fact]
    public async Task SendMessageHandler_AttachesWebPagePreview_AndRespectsNoWebpageFlag()
    {
        using var mongo = EmbeddedMongoServer.Start();
        var captured = new List<SendMessageInput>();

        var messageAppService = new Mock<IMessageAppService>();
        messageAppService.Setup(x => x.SendMessageAsync(It.IsAny<List<SendMessageInput>>()))
            .Callback<List<SendMessageInput>>(list => captured.AddRange(list))
            .Returns(Task.CompletedTask);

        var scraper = new Mock<IWebPageScraperService>();
        scraper.Setup(x => x.ExtractFirstUrl("Read https://example.com/news now", It.IsAny<IList<IMessageEntity>?>()))
            .Returns("https://example.com/news");
        var webPage = new Schema.TWebPage
        {
            Id = 900,
            Url = "https://example.com/news",
            DisplayUrl = "example.com/news",
            Hash = 12345,
            Title = "Breaking News"
        };
        scraper.Setup(x => x.GetWebPageAsync("https://example.com/news", 0, CallerUserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(webPage);

        var keys = new HashSet<string>();
        var redisDb = InMemoryDedupRedisProxy.Create(keys);
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(x => x.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(redisDb);

        var handler = new SendMessageHandler(
            messageAppService.Object,
            new PeerHelper(),
            Mock.Of<IChannelAppService>(),
            Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions()),
            Mock.Of<IQueryProcessor>(),
            redis.Object,
            mongo.Database,
            Mock.Of<IBotFatherBotService>(),
            Mock.Of<IPremiumBotService>(),
            Mock.Of<IObjectMessageSender>(),
            Mock.Of<IPrivacyAppService>(),
            Mock.Of<IMessageEffectAppService>(),
            NullLogger<SendMessageHandler>.Instance,
            Mock.Of<IBotBroadcastLimiter>(),
            paidMessagesPolicyService: null,
            blockCacheAppService: Mock.Of<IBlockCacheAppService>(),
            webPageScraperService: scraper.Object);

        // With NoWebpage = false -> attaches webpage preview and sets MessageType.Url
        await handler.HandleAsync(CreateRequestInput(), new RequestSendMessage
        {
            Peer = new TInputPeerUser { UserId = 2002 },
            Message = "Read https://example.com/news now",
            RandomId = 10001L,
            NoWebpage = false
        });

        captured.Count.ShouldBe(1);
        captured[0].Media.ShouldBeOfType<TMessageMediaWebPage>().Webpage.ShouldBeSameAs(webPage);
        captured[0].MessageType.ShouldBe(MessageType.Url);

        // With NoWebpage = true -> does NOT scrape or attach webpage media
        await handler.HandleAsync(CreateRequestInput(), new RequestSendMessage
        {
            Peer = new TInputPeerUser { UserId = 2002 },
            Message = "Read https://example.com/news now",
            RandomId = 10002L,
            NoWebpage = true
        });

        captured.Count.ShouldBe(2);
        captured[1].Media.ShouldBeNull();
        scraper.Verify(x => x.GetWebPageAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Scraper_BlocksSsrfOnOgImage_WhileStillReturningMetadata()
    {
        var requestedUrls = new List<string>();
        const string html = """
            <html>
            <head>
              <meta property="og:title" content="Safe Page" />
              <meta property="og:description" content="Metadata still works" />
              <meta property="og:image" content="http://127.0.0.1/internal.png" />
            </head>
            <body><p>Body text</p></body>
            </html>
            """;

        var handler = new DelegateHttpMessageHandler((req, _) =>
        {
            requestedUrls.Add(req.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(html, Encoding.UTF8, "text/html")
            });
        });

        var storedFileStorage = new Mock<IStoredFileStorage>();
        var service = new WebPageScraperService(
            mongoDatabase: null,
            OptionsOf(new WebPageOptions { Enabled = true, AllowPrivateIps = false }),
            NullLogger<WebPageScraperService>.Instance,
            storedFileStorage.Object,
            fileReferenceHelper: null,
            commandBus: null,
            handler,
            (_, _) => Task.FromResult(new[] { PublicIp }));

        var page = (await service.GetWebPageAsync("https://example.com/safe"))
            .ShouldBeOfType<Schema.TWebPage>();
        page.Title.ShouldBe("Safe Page");
        page.Photo.ShouldBeNull();
        requestedUrls.ShouldBe(["https://example.com/safe"]);
        storedFileStorage.Verify(
            x => x.UploadFileAsync(It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()),
            Times.Never);
    }

    [Fact]
    public void ExtractFirstUrl_HandlesTextUrlEntitiesPlainUrlsAndSkipsNonHttpSchemes()
    {
        var service = new WebPageScraperService(
            mongoDatabase: null,
            OptionsOf(new WebPageOptions()),
            NullLogger<WebPageScraperService>.Instance,
            storedFileStorage: null,
            fileReferenceHelper: null,
            commandBus: null,
            httpMessageHandler: null,
            dnsResolver: null);

        service.ExtractFirstUrl("Visit example.com/docs today").ShouldBe("https://example.com/docs");
        service.ExtractFirstUrl(
            "Click here or open https://second.example.com",
            [
                new TMessageEntityTextUrl { Offset = 0, Length = 5, Url = "tg://resolve?domain=test" },
                new TMessageEntityTextUrl { Offset = 6, Length = 4, Url = "https://first.example.com/path" }
            ]).ShouldBe("https://first.example.com/path");
        service.ExtractFirstUrl("Plain text with build.gradle only").ShouldBeNull();
    }

    private static MediaHelper CreateMediaHelper(IWebPageScraperService? scraperService = null)
    {
        var serverOpts = new Mock<IOptionsMonitor<MyTelegramMessengerServerOptions>>();
        serverOpts.Setup(x => x.CurrentValue).Returns(new MyTelegramMessengerServerOptions());

        return new MediaHelper(
            serverOpts.Object,
            Mock.Of<ICacheManager<UserCacheItem>>(),
            Mock.Of<IQueryProcessor>(),
            new PeerHelper(),
            Mock.Of<IObjectMapper>(),
            Mock.Of<ICommandBus>(),
            NullLogger<MediaHelper>.Instance,
            Mock.Of<IFileReferenceHelper>(),
            Mock.Of<IMongoDatabase>(),
            Mock.Of<IStoryAccessService>(),
            scraperService);
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    private class InMemoryDedupRedisProxy : DispatchProxy
    {
        private HashSet<string> _keys = [];

        public static IDatabase Create(HashSet<string> keys)
        {
            var proxy = Create<IDatabase, InMemoryDedupRedisProxy>();
            ((InMemoryDedupRedisProxy)(object)proxy)._keys = keys;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IDatabaseAsync.StringSetAsync) && args is { Length: > 0 })
            {
                var key = args[0]?.ToString() ?? string.Empty;
                return Task.FromResult(_keys.Add(key));
            }

            if (targetMethod?.Name == nameof(IDatabaseAsync.KeyDeleteAsync) && args is { Length: > 0 })
            {
                var key = args[0]?.ToString() ?? string.Empty;
                return Task.FromResult(_keys.Remove(key));
            }

            return null;
        }
    }
}
