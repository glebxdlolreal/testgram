extern alias DataSeeder;
extern alias MyPortal;
extern alias SmsSender;

using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using MyTelegram;
using MyTelegram.Abstractions;
using MyTelegram.Messenger;
using MyTelegram.Messenger.Handlers.LatestLayer.Help;
using MyTelegram.Messenger.Handlers.LatestLayer.Upload;
using MyTelegram.Messenger.Services.Upload;
using MyTelegram.Messenger.Services.VideoProcessing;
using MyTelegram.Messenger.Services.WebFiles;
using MyTelegram.Schema;
using MyTelegram.Schema.Help;
using MyTelegram.Schema.Upload;
using MyTelegram.Services.Services;
using Shouldly;

namespace MyTelegram.Messenger.Tests.Infra;

public sealed class UploadCdnSmsPortalSeederTests
{
    [Fact]
    public async Task GetFileHashesHandler_ReadsFromStoredFileStorageAndHonorsOffset()
    {
        var data = new byte[200_000]; // > 128 KB => 2 chunks: 131072 + 68928
        RandomNumberGenerator.Fill(data);

        var storage = new Mock<IStoredFileStorage>();
        storage.Setup(s => s.DownloadToFileAsync(999L, It.IsAny<string>(), null, It.IsAny<CancellationToken>()))
            .Callback<long, string, string?, CancellationToken>((_, path, _, _) => File.WriteAllBytes(path, data))
            .ReturnsAsync(true);

        var db = CreateEmptyMongoDatabase();
        var handler = new GetFileHashesHandler(db, storage.Object, NullLogger<GetFileHashesHandler>.Instance);

        var allHashes = await InvokeHandlerAsync<TVector<IFileHash>>(handler, new RequestGetFileHashes
        {
            Location = new TInputDocumentFileLocation { Id = 999L, AccessHash = 1, FileReference = ReadOnlyMemory<byte>.Empty, ThumbSize = string.Empty },
            Offset = 0
        });
        allHashes.Count.ShouldBe(2);
        var h0 = allHashes[0].ShouldBeOfType<TFileHash>();
        h0.Offset.ShouldBe(0);
        h0.Limit.ShouldBe(131072);
        h0.Hash.ToArray().ShouldBe(SHA256.HashData(data.AsSpan(0, 131072)));

        var h1 = allHashes[1].ShouldBeOfType<TFileHash>();
        h1.Offset.ShouldBe(131072);
        h1.Limit.ShouldBe(68928);
        h1.Hash.ToArray().ShouldBe(SHA256.HashData(data.AsSpan(131072, 68928)));

        // Non-zero offset skips first chunk.
        var offsetHashes = await InvokeHandlerAsync<TVector<IFileHash>>(handler, new RequestGetFileHashes
        {
            Location = new TInputDocumentFileLocation { Id = 999L, AccessHash = 1, FileReference = ReadOnlyMemory<byte>.Empty, ThumbSize = string.Empty },
            Offset = 131072
        });
        offsetHashes.Count.ShouldBe(1);
        offsetHashes[0].ShouldBeOfType<TFileHash>().Hash.ToArray().ShouldBe(h1.Hash.ToArray());
    }

    [Fact]
    public async Task WebFileMediaResolver_FetchesGeoTileAndAlbumCover_AndBlocksSsrf()
    {
        var opts = CreateOptionsMonitor(new MyTelegramMessengerServerOptions
        {
            WebFiles = new WebFilesConfig
            {
                GeoTileEnabled = true,
                GeoTileUrlTemplate = "https://tiles.example.org/{z}/{x}/{y}.png",
                AudioCoverLookupEnabled = true,
                AudioCoverSearchUrl = "https://music.example.org/search"
            }
        });

        var fakePng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        var fakeJpg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0x02 };
        var requestedUrls = new List<string>();

        var httpHandler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            requestedUrls.Add(url);
            if (url.Contains("tiles.example.org"))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fakePng) };
                resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
                return resp;
            }
            if (url.Contains("music.example.org/search"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"results\":[{\"artworkUrl100\":\"https://cdn.example.org/art/100x100bb.jpg\"}]}", Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("cdn.example.org/art/600x600bb.jpg"))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fakeJpg) };
                resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
                return resp;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var resolver = new WebFileMediaResolver(
            CreateEmptyMongoDatabase(),
            opts,
            NullLogger<WebFileMediaResolver>.Instance,
            documentReader: null,
            httpClient: new HttpClient(httpHandler),
            dnsResolver: (host, _) => Task.FromResult<IPAddress[]>(
                host.Contains("private") ? [IPAddress.Parse("10.0.0.1")] : [IPAddress.Parse("93.184.216.34")]));

        // SSRF checks
        (await resolver.IsSafeExternalUrlAsync("http://tiles.example.org/1/2/3.png", default)).ShouldBeFalse();
        (await resolver.IsSafeExternalUrlAsync("https://127.0.0.1/secret", default)).ShouldBeFalse();
        (await resolver.IsSafeExternalUrlAsync("https://169.254.169.254/latest/meta-data/", default)).ShouldBeFalse();
        (await resolver.IsSafeExternalUrlAsync("https://private.example.org/x", default)).ShouldBeFalse();
        (await resolver.IsSafeExternalUrlAsync("https://tiles.example.org/1/2/3.png", default)).ShouldBeTrue();

        // GeoPoint webfile via GetWebFileHandler
        var webHandler = new GetWebFileHandler(
            new Mock<IWebDocumentUrlSigner>().Object,
            new Mock<IWebFileFetcher>().Object,
            NullLogger<GetWebFileHandler>.Instance,
            resolver);

        var geoRes = (await InvokeHandlerAsync<IWebFile>(webHandler, new RequestGetWebFile
        {
            Location = new TInputWebFileGeoPointLocation
            {
                GeoPoint = new TInputGeoPoint { Lat = 51.5074, Long = -0.1278 },
                AccessHash = 1,
                W = 256,
                H = 256,
                Zoom = 14,
                Scale = 1
            },
            Offset = 0,
            Limit = 1024
        })).ShouldBeOfType<TWebFile>();
        geoRes.MimeType.ShouldBe("image/png");
        geoRes.Bytes.ToArray().ShouldBe(fakePng);

        // Audio album cover webfile via GetWebFileHandler (requests upgraded 600x600bb artwork when Small=false)
        var audioRes = (await InvokeHandlerAsync<IWebFile>(webHandler, new RequestGetWebFile
        {
            Location = new TInputWebFileAudioAlbumThumbLocation
            {
                Small = false,
                Title = "Bohemian Rhapsody",
                Performer = "Queen"
            },
            Offset = 0,
            Limit = 1024
        })).ShouldBeOfType<TWebFile>();
        audioRes.MimeType.ShouldBe("image/jpeg");
        audioRes.Bytes.ToArray().ShouldBe(fakeJpg);
        requestedUrls.ShouldContain("https://cdn.example.org/art/600x600bb.jpg");
    }

    [Fact]
    public async Task SelfHostedCdn_ServesConfigEncryptedChunksHashesAndReupload()
    {
        using var rsa = RSA.Create(2048);
        var pubPem = rsa.ExportRSAPublicKeyPem();

        var plaintext = new byte[150_000];
        RandomNumberGenerator.Fill(plaintext);

        var storage = new Mock<IStoredFileStorage>();
        storage.Setup(s => s.DownloadToFileAsync(700L, It.IsAny<string>(), null, It.IsAny<CancellationToken>()))
            .Callback<long, string, string?, CancellationToken>((_, path, _, _) => File.WriteAllBytes(path, plaintext))
            .ReturnsAsync(true);

        var opts = CreateOptionsMonitor(new MyTelegramMessengerServerOptions
        {
            Cdn = new CdnConfig
            {
                Enabled = true,
                DcId = 203,
                PublicKeyPem = pubPem,
                SigningKey = "unit-test-cdn-signing-secret"
            }
        });

        var config = new ConfigurationBuilder().Build();
        var cdnService = new CdnFileService(
            CreateEmptyMongoDatabase(),
            storage.Object,
            opts,
            config,
            NullLogger<CdnFileService>.Instance);

        // 1. help.getCdnConfig returns configured DC & RSA public key
        var cdnCfg = (await InvokeHandlerAsync<ICdnConfig>(new GetCdnConfigHandler(cdnService), new RequestGetCdnConfig()))
            .ShouldBeOfType<TCdnConfig>();
        var pubKey = cdnCfg.PublicKeys.ShouldHaveSingleItem().ShouldBeOfType<TCdnPublicKey>();
        pubKey.DcId.ShouldBe(203);
        pubKey.PublicKey.ShouldBe(pubPem.Trim());

        // 2. Issue token + download encrypted chunk at non-zero block-aligned offset + decrypt back to plaintext
        var key = RandomNumberGenerator.GetBytes(32);
        var iv = RandomNumberGenerator.GetBytes(16);
        var token = cdnService.CreateFileToken(700L, key, iv);

        var cdnFile = (await InvokeHandlerAsync<ICdnFile>(new GetCdnFileHandler(cdnService), new RequestGetCdnFile
        {
            FileToken = token,
            Offset = 65536,
            Limit = 32768
        })).ShouldBeOfType<TCdnFile>();
        cdnFile.Bytes.Length.ShouldBe(32768);
        var decrypted = CdnFileService.EncryptAesCtrAtOffset(cdnFile.Bytes.ToArray(), key, iv, 65536);
        decrypted.ShouldBe(plaintext.AsSpan(65536, 32768).ToArray());

        // 3. upload.getCdnFileHashes & upload.reuploadCdnFile return real 128 KB SHA-256 chunks
        var hashes = await InvokeHandlerAsync<TVector<IFileHash>>(new GetCdnFileHashesHandler(cdnService), new RequestGetCdnFileHashes
        {
            FileToken = token,
            Offset = 0
        });
        hashes.Count.ShouldBe(2);
        hashes[0].ShouldBeOfType<TFileHash>().Hash.ToArray().ShouldBe(SHA256.HashData(plaintext.AsSpan(0, 131072)));

        var reuploaded = await InvokeHandlerAsync<TVector<IFileHash>>(new ReuploadCdnFileHandler(cdnService), new RequestReuploadCdnFile
        {
            FileToken = token,
            RequestToken = token
        });
        reuploaded.Count.ShouldBe(2);
    }

    [Fact]
    public async Task SmsSenders_VonageSendsAndTwilioSupportsMessagingServiceSidWithoutFromNumber()
    {
        // 1. VonageSmsSender sends expected form payload and succeeds on status "0"
        string? capturedForm = null;
        var handler = new StubHttpMessageHandler(req =>
        {
            capturedForm = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"messages\":[{\"status\":\"0\",\"message-id\":\"vonage-123\"}]}", Encoding.UTF8, "application/json")
            };
        });

        var vonageOpts = CreateOptionsMonitor(new SmsSender::MyTelegram.SmsSender.VonageSmsOptions
        {
            Enabled = true,
            BrandName = "TestGram",
            ApiKey = "k-123",
            ApiSecret = "s-456",
            ApiBaseUrl = "https://rest.nexmo.com/sms/json"
        });
        var vonage = new SmsSender::MyTelegram.SmsSender.VonageSmsSender(
            vonageOpts,
            NullLogger<SmsSender::MyTelegram.SmsSender.VonageSmsSender>.Instance,
            new HttpClient(handler));

        await vonage.SendAsync(new SmsSender::MyTelegram.SmsSender.SmsMessage("+1-555-010-2030", "Code: 54321"));
        capturedForm.ShouldNotBeNull();
        capturedForm!.ShouldContain("api_key=k-123");
        capturedForm.ShouldContain("to=15550102030");
        capturedForm.ShouldContain("from=TestGram");

        // 2. TwilioSmsSender does NOT throw in constructor (lazy init) and allows MessagingServiceSId without FromNumber.
        var twilioOpts = new SmsSender::MyTelegram.SmsSender.TwilioSmsOptions
        {
            Enabled = true,
            AccountSId = "AC123",
            AuthToken = "tok123",
            FromNumber = string.Empty,
            MessagingServiceSId = "MG999"
        };
        var twilio = new SmsSender::MyTelegram.SmsSender.TwilioSmsSender(
            CreateOptionsMonitor(twilioOpts),
            NullLogger<SmsSender::MyTelegram.SmsSender.TwilioSmsSender>.Instance);
        twilio.Enabled.ShouldBeTrue();

        Should.NotThrow(() => SmsSender::MyTelegram.SmsSender.TwilioSmsSender.ValidateOptions(twilioOpts));

        var badTwilio = new SmsSender::MyTelegram.SmsSender.TwilioSmsOptions
        {
            Enabled = true,
            AccountSId = "AC123",
            AuthToken = "tok123"
        };
        Should.Throw<ArgumentException>(() => SmsSender::MyTelegram.SmsSender.TwilioSmsSender.ValidateOptions(badTwilio));
    }

    [Fact]
    public void MyPortal_SecretProtector_UsesDeterministicFallbackKeyAcrossRestarts()
    {
        var portalOpts = Microsoft.Extensions.Options.Options.Create(new MyPortal::MyTelegram.MyPortal.PortalOptions
        {
            EncryptionKeyBase64 = string.Empty
        });
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["App:AccessHashSecretKey"] = "shared-deployment-secret-key"
            })
            .Build();

        // Two separate instances simulate a server restart; ciphertext encrypted by #1 decrypts cleanly in #2.
        var protector1 = new MyPortal::MyTelegram.MyPortal.Services.SecretProtector(
            portalOpts, NullLogger<MyPortal::MyTelegram.MyPortal.Services.SecretProtector>.Instance, config);
        var protector2 = new MyPortal::MyTelegram.MyPortal.Services.SecretProtector(
            portalOpts, NullLogger<MyPortal::MyTelegram.MyPortal.Services.SecretProtector>.Instance, config);

        var cipher = protector1.Encrypt("super-secret-fcm-json");
        protector2.Decrypt(cipher).ShouldBe("super-secret-fcm-json");

        // PortalOptions defaults must NOT reference xie.su.
        var defaults = new MyPortal::MyTelegram.MyPortal.PortalOptions();
        defaults.PublicDomain.ShouldNotContain("xie.su");
        defaults.MainSiteUrl.ShouldNotContain("xie.su");
    }

    [Fact]
    public async Task ContentManifestDataSeeder_RespectsAutoSeedFlagAndUpsertsWithoutOverwritingOrTouchingEventFlow()
    {
        // 1. AutoSeedContent=false -> completely skips DB writes.
        var disabledDb = new Mock<IMongoDatabase>(MockBehavior.Strict);
        var disabledSeeder = new DataSeeder::MyTelegram.DataSeeder.DataSeeders.ContentManifestDataSeeder(
            disabledDb.Object,
            Microsoft.Extensions.Options.Options.Create(new DataSeeder::MyTelegram.DataSeeder.MyTelegramDataSeederOptions { AutoSeedContent = false }),
            NullLogger<DataSeeder::MyTelegram.DataSeeder.DataSeeders.ContentManifestDataSeeder>.Instance);
        await disabledSeeder.SeedAsync();
        disabledDb.Verify(d => d.GetCollection<BsonDocument>(It.IsAny<string>(), It.IsAny<MongoCollectionSettings?>()), Times.Never);

        // 2. AutoSeedContent=true -> upserts missing manifest entries, skips eventflow-* collections, never overwrites existing docs.
        var touchedCollections = new HashSet<string>();
        var upsertedIds = new List<string>();
        var mockCol = new Mock<IMongoCollection<BsonDocument>>();
        var mockIndexes = new Mock<IMongoIndexManager<BsonDocument>>();
        mockIndexes.Setup(i => i.CreateManyAsync(It.IsAny<IEnumerable<CreateIndexModel<BsonDocument>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["ok"]);
        mockCol.SetupGet(c => c.Indexes).Returns(mockIndexes.Object);
        mockCol.Setup(c => c.UpdateOneAsync(
                It.IsAny<FilterDefinition<BsonDocument>>(),
                It.IsAny<UpdateDefinition<BsonDocument>>(),
                It.IsAny<UpdateOptions>(),
                It.IsAny<CancellationToken>()))
            .Callback<FilterDefinition<BsonDocument>, UpdateDefinition<BsonDocument>, UpdateOptions, CancellationToken>((f, u, opts, _) =>
            {
                opts.IsUpsert.ShouldBeTrue();
                upsertedIds.Add(u.ToString() ?? "update");
            })
            .ReturnsAsync(new UpdateResult.Acknowledged(0, 0, BsonValue.Create("new")));

        var db = new Mock<IMongoDatabase>();
        db.Setup(d => d.GetCollection<BsonDocument>(It.IsAny<string>(), It.IsAny<MongoCollectionSettings?>()))
            .Callback<string, MongoCollectionSettings?>((name, _) => touchedCollections.Add(name))
            .Returns(mockCol.Object);

        var tempManifest = Path.Combine(Path.GetTempPath(), $"manifest-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(tempManifest, """
            {
              "collections": {
                "eventflow-userreadmodel": [{ "_id": "forbidden-1", "Name": "nope" }],
                "custom_content_items": [{ "_id": "item-1", "Label": "Hello" }]
              }
            }
            """);

            var enabledSeeder = new DataSeeder::MyTelegram.DataSeeder.DataSeeders.ContentManifestDataSeeder(
                db.Object,
                Microsoft.Extensions.Options.Options.Create(new DataSeeder::MyTelegram.DataSeeder.MyTelegramDataSeederOptions
                {
                    AutoSeedContent = true,
                    ContentManifestPath = tempManifest
                }),
                NullLogger<DataSeeder::MyTelegram.DataSeeder.DataSeeders.ContentManifestDataSeeder>.Instance);

            await enabledSeeder.SeedAsync();

            touchedCollections.ShouldContain("custom_content_items");
            touchedCollections.ShouldContain("content_manifests");
            touchedCollections.ShouldContain("group_call_donors");
            touchedCollections.Any(c => c.StartsWith("eventflow-", StringComparison.OrdinalIgnoreCase)).ShouldBeFalse();
            upsertedIds.Count.ShouldBeGreaterThanOrEqualTo(4);
        }
        finally
        {
            if (File.Exists(tempManifest)) File.Delete(tempManifest);
        }
    }

    private static IOptionsMonitor<T> CreateOptionsMonitor<T>(T value)
    {
        var mock = new Mock<IOptionsMonitor<T>>();
        mock.SetupGet(m => m.CurrentValue).Returns(value);
        return mock.Object;
    }

    private static IMongoDatabase CreateEmptyMongoDatabase()
    {
        var emptyCursor = new Mock<IAsyncCursor<BsonDocument>>();
        emptyCursor.Setup(c => c.MoveNext(It.IsAny<CancellationToken>())).Returns(false);
        emptyCursor.Setup(c => c.MoveNextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        emptyCursor.SetupGet(c => c.Current).Returns([]);

        var col = new Mock<IMongoCollection<BsonDocument>>();
        col.Setup(c => c.FindAsync(
                It.IsAny<FilterDefinition<BsonDocument>>(),
                It.IsAny<FindOptions<BsonDocument, BsonDocument>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(emptyCursor.Object);
        col.Setup(c => c.ReplaceOneAsync(
                It.IsAny<FilterDefinition<BsonDocument>>(),
                It.IsAny<BsonDocument>(),
                It.IsAny<ReplaceOptions>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReplaceOneResult.Acknowledged(1, 1, null));

        var db = new Mock<IMongoDatabase>();
        db.Setup(d => d.GetCollection<BsonDocument>(It.IsAny<string>(), It.IsAny<MongoCollectionSettings?>()))
            .Returns(col.Object);
        return db.Object;
    }

    private static async Task<TResult> InvokeHandlerAsync<TResult>(object handler, IObject request)
    {
        var input = new RequestInput("conn-1", ConnectionType.Generic, Guid.NewGuid(), 0, 1, 1, 100, 200, 200, 224, 0, DeviceType.Desktop, "127.0.0.1", 1, 200);
        var method = handler.GetType().GetMethod("HandleCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task<TResult>)method.Invoke(handler, [input, request])!;
        return await task;
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
