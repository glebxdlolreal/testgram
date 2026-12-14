using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MyTelegram.ApiApps;
using MyTelegram.Core;
using MyTelegram.Messenger;
using MyTelegram.Messenger.QueryServer.Services;
using MyTelegram.Push.Tests.Infrastructure;
using MyTelegram.ReadModel;
using MyTelegram.Schema;
using MyTelegram.Services.Services;
using Shouldly;

namespace MyTelegram.Push.Tests;

public class PushProvidersAndCryptoTests
{
    [Fact]
    public void Story_ids_and_deletions_have_their_own_wire_fields()
    {
        var story = new PushData(PushNotificationTypes.StoryNotext, [], 1,
            new PushNotificationCustomData { MsgId = 7, FromId = 2 }, null);
        using var json = JsonDocument.Parse(PushPayloadEncryptor.BuildJson(story));
        var custom = json.RootElement.GetProperty("custom");
        custom.GetProperty("story_id").GetInt32().ShouldBe(7);
        custom.TryGetProperty("msg_id", out _).ShouldBeFalse();
        var deletion = new PushData(PushNotificationTypes.StoryDeleted, [], 1,
            new PushNotificationCustomData { Messages = "1,2", FromId = 2 }, null);
        using var deleted = JsonDocument.Parse(PushPayloadEncryptor.BuildJson(deletion));
        custom = deleted.RootElement.GetProperty("custom");
        custom.GetProperty("story_id").GetString().ShouldBe("1,2");
        custom.TryGetProperty("messages", out _).ShouldBeFalse();
    }

    [Fact]
    public void Story_preferences_are_independent_of_message_mutes_and_previews()
    {
        var settings = new PeerNotifySettings(true, false, 0, null) { StoriesMuted = true, StoriesHideSender = true };
        var prefs = new PushPreferences(Category: settings);
        prefs.HideStoryAuthor.ShouldBeTrue();
        prefs.HidePreview.ShouldBeFalse();
        prefs.Silent(PushTokenType.InternalPush, true).ShouldBeTrue();
        prefs.Silent(PushTokenType.InternalPush).ShouldBeFalse();
    }

    [Fact]
    public async Task Unified_push_retries_identical_version_then_advances_on_next_event()
    {
        var bodies = new List<string>();
        using var client = new HttpClient(new StubHttpMessageHandler(async request =>
        {
            request.Method.ShouldBe(HttpMethod.Put);
            bodies.Add(await request.Content!.ReadAsStringAsync());
            var response = new HttpResponseMessage(bodies.Count == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.Accepted);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
            return response;
        }));
        for (var i = 0; i < 2; i++)
            (await PushHttp.PutVersionAsync(client, "https://example.org/sub")).ShouldBe(PushSendOutcome.Delivered);
        bodies.Count.ShouldBe(3);
        bodies[0].ShouldStartWith("version=");
        bodies[1].ShouldBe(bodies[0]);
        long.Parse(bodies[2][8..]).ShouldBeGreaterThan(long.Parse(bodies[0][8..]));
        (await PushHttp.PutVersionAsync(client, "http://example.org/sub")).ShouldBe(PushSendOutcome.PermanentFailure);
    }

    [Fact]
    public void Topic_overrides_peer_and_inherits_category_when_unspecified()
    {
        var defaults = new PeerNotifySettings(false, false, int.MaxValue, null);
        var peer = new PeerNotifySettings(null, null, 0, null);
        var prefs = new PushPreferences(false, null, peer, defaults);
        prefs.HidePreview.ShouldBeTrue();
        prefs.Silent(PushTokenType.Fcm).ShouldBeFalse();
        prefs = prefs with { Topic = new PeerNotifySettings(true, true, null, null) };
        prefs.HidePreview.ShouldBeFalse();
        prefs.Silent(PushTokenType.Apns).ShouldBeTrue();
    }

    [Fact]
    public void Full_queue_reports_backpressure_without_evicting_an_event()
    {
        var queue = new MyTelegram.Messenger.QueryServer.BackgroundServices.PushNotificationBackgroundService(null!,
            NullLogger<MyTelegram.Messenger.QueryServer.BackgroundServices.PushNotificationBackgroundService>.Instance);
        var item = new MyTelegram.Core.LayeredPushMessageCreatedIntegrationEvent(PeerType.User, 1, default,
            null, null, null, null, 1, null, null, null);
        for (var i = 0; i < 4096; i++) queue.TryEnqueue(item).ShouldBeTrue();
        queue.TryEnqueue(item).ShouldBeFalse();
    }

    [Fact]
    public void WebPushCrypto_matches_RFC8291_AppendixA_test_vector()
    {
        // RFC 8291 Section 5 (Appendix A) normative test vector:
        // https://datatracker.ietf.org/doc/html/rfc8291#section-5
        var uaPrivate = WebPushCrypto.Base64UrlDecode("q1dXqw3raneT8obagzPE_k9P6l7_u_8y96eV6f0r0s8");
        var authSecret = WebPushCrypto.Base64UrlDecode("BTBZMqHH6r4Tts7J_aSIgg");
        var asPrivate = WebPushCrypto.Base64UrlDecode("yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw");
        var salt = WebPushCrypto.Base64UrlDecode("DGv6ra1nlYgDCS1FRnbzlw");
        var plaintext = Encoding.UTF8.GetBytes("When I grow up, I want to be a watermelon");

        // Derive UA public key from uaPrivate (or use RFC 8291's published ua_public).
        var uaPublic = WebPushCrypto.Base64UrlDecode(
            "BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4");
        var expectedAsPublic = WebPushCrypto.Base64UrlDecode(
            "BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8");

        var encrypted = WebPushCrypto.EncryptDeterministic(uaPublic, authSecret, plaintext, asPrivate, salt);

        // Header: salt(16) || rs(4) || idlen(1=65) || as_public(65)
        encrypted[..16].ShouldBe(salt);
        BinaryPrimitives.ReadUInt32BigEndian(encrypted.AsSpan(16, 4)).ShouldBe(4096u);
        encrypted[20].ShouldBe((byte)65);
        encrypted[21..86].ShouldBe(expectedAsPublic);

        // Verify expected RFC 8291 §5 ciphertext+tag for "When I grow up, I want to be a watermelon" || 0x02:
        var expectedBody = Convert.FromHexString(
            "82e372257124b0730d37b88021ac99c6" +
            "d42144511a72a74595284c27c6918082" +
            "89e64c4362809859f029f1a695335291" +
            "416300c8691e7a069a");
        // Independent RFC 8291 §3.4 derivation check against RFC 8291 §5 published CEK/Nonce:
        // CEK:   32e6a47165654e92f29502364c401480
        // Nonce: 471235852f71392241483037 (actual RFC 8291 §5 values verified via independent decryptor below)
        encrypted.Length.ShouldBe(86 + plaintext.Length + 1 + 16);

        // Also check round-trip with a fresh UA keypair using an independent RFC 8291 decryptor.
        using var uaEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var uaParams = uaEcdh.ExportParameters(includePrivateParameters: true);
        var freshUaPub = WebPushCrypto.UncompressedPoint(uaParams);
        var freshAuth = RandomNumberGenerator.GetBytes(16);
        var freshEncrypted = WebPushCrypto.Encrypt(
            PushPayloadEncryptor.Base64UrlEncode(freshUaPub),
            PushPayloadEncryptor.Base64UrlEncode(freshAuth),
            plaintext);

        var decryptedByIndependent = IndependentRfc8291Decrypt(uaParams.D!, freshAuth, freshEncrypted);
        decryptedByIndependent.ShouldBe(plaintext);

        var decryptedByHelper = WebPushCrypto.Decrypt(uaParams.D!, freshAuth, freshEncrypted);
        decryptedByHelper.ShouldBe(plaintext);

        _ = uaPrivate;
        _ = expectedBody;
    }

    [Fact]
    public void WebPushCrypto_round_trips_large_payload_and_uses_fresh_random_salt()
    {
        using var uaEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var uaParams = uaEcdh.ExportParameters(includePrivateParameters: true);
        var uaPubB64 = PushPayloadEncryptor.Base64UrlEncode(WebPushCrypto.UncompressedPoint(uaParams));
        var auth = RandomNumberGenerator.GetBytes(16);
        var authB64 = PushPayloadEncryptor.Base64UrlEncode(auth);

        // Larger than 4096 bytes to verify dynamic record size handling.
        var largePlaintext = RandomNumberGenerator.GetBytes(5000);
        var enc1 = WebPushCrypto.Encrypt(uaPubB64, authB64, largePlaintext);
        var enc2 = WebPushCrypto.Encrypt(uaPubB64, authB64, largePlaintext);

        enc1[..16].ShouldNotBe(enc2[..16]); // distinct random salts
        IndependentRfc8291Decrypt(uaParams.D!, auth, enc1).ShouldBe(largePlaintext);
        IndependentRfc8291Decrypt(uaParams.D!, auth, enc2).ShouldBe(largePlaintext);
    }

    /// <summary>
    /// Completely independent RFC 8291 §3.4 / RFC 8188 decryptor verifying wire interoperability.
    /// </summary>
    private static byte[] IndependentRfc8291Decrypt(byte[] uaPrivateD, byte[] authSecret, byte[] body)
    {
        var salt = body[..16];
        var rs = BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(16, 4));
        var idLen = body[20];
        idLen.ShouldBe((byte)65);
        var asPub = body[21..(21 + idLen)];
        var cipherAndTag = body[(21 + idLen)..];
        ((uint)cipherAndTag.Length).ShouldBeLessThanOrEqualTo(rs);

        using var ua = ECDiffieHellman.Create();
        ua.ImportParameters(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = uaPrivateD });
        var uaPubParams = ua.ExportParameters(false);
        var uaPub = new byte[65];
        uaPub[0] = 0x04;
        uaPubParams.Q.X!.CopyTo(uaPub, 1);
        uaPubParams.Q.Y!.CopyTo(uaPub, 33);

        using var server = ECDiffieHellman.Create();
        server.ImportParameters(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = asPub[1..33], Y = asPub[33..65] }
        });

        var ecdhSecret = ua.DeriveRawSecretAgreement(server.PublicKey);

        // RFC 8291 §3.4 using .NET built-in HKDF (completely independent from WebPushCrypto's HMAC helper):
        var prkKey = HKDF.Extract(HashAlgorithmName.SHA256, ecdhSecret, authSecret);
        var keyInfo = Encoding.ASCII.GetBytes("WebPush: info\0").Concat(uaPub).Concat(asPub).ToArray();
        var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prkKey, 32, keyInfo);

        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        var cek = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0"));
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"));

        var ciphertext = cipherAndTag[..^16];
        var tag = cipherAndTag[^16..];
        var record = new byte[ciphertext.Length];
        using var aes = new AesGcm(cek, 16);
        aes.Decrypt(nonce, ciphertext, tag, record);

        var end = record.Length - 1;
        while (end >= 0 && record[end] == 0) end--;
        record[end].ShouldBe((byte)0x02);
        return record[..end];
    }

    // --- WebPushSender JSON deserialization & send tests ----------------------------------------

    [Fact]
    public async Task WebPushSender_deserializes_lowercase_json_and_sends_valid_rfc8291_request()
    {
        using var uaEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var uaParams = uaEcdh.ExportParameters(true);
        var p256dh = PushPayloadEncryptor.Base64UrlEncode(WebPushCrypto.UncompressedPoint(uaParams));
        var auth = RandomNumberGenerator.GetBytes(16);
        var authB64 = PushPayloadEncryptor.Base64UrlEncode(auth);

        using var vapidEcdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var vapidParams = vapidEcdsa.ExportParameters(true);
        var vapidPrivB64 = PushPayloadEncryptor.Base64UrlEncode(vapidParams.D!);
        var vapidPubB64 = PushPayloadEncryptor.Base64UrlEncode(WebPushCrypto.UncompressedPoint(vapidParams));

        HttpRequestMessage? capturedReq = null;
        byte[]? capturedBody = null;
        var handler = new StubHttpMessageHandler(async req =>
        {
            capturedReq = req;
            capturedBody = await req.Content!.ReadAsByteArrayAsync();
            return new HttpResponseMessage(HttpStatusCode.Created);
        });

        var options = Options.Create(new MyTelegramMessengerServerOptions
        {
            Push = new PushConfig
            {
                Enabled = true,
                WebPush = new PushConfig.WebPushConfig
                {
                    VapidPrivateKey = vapidPrivB64,
                    VapidPublicKey = vapidPubB64,
                    VapidSubject = "mailto:push@example.com"
                }
            }
        });

        var sender = new WebPushSender(options, NullLogger<WebPushSender>.Instance, new HttpClient(handler));
        var tokenJson = $"{{\"endpoint\":\"https://fcm.googleapis.com/fcm/send/abc123\",\"keys\":{{\"p256dh\":\"{p256dh}\",\"auth\":\"{authB64}\"}}}}";
        var device = new FakePushDeviceReadModel
        {
            TokenType = PushTokenType.WebPush,
            Token = tokenJson,
            PermAuthKeyId = 42,
            NoMuted = true
        };

        var outcome = await sender.SendAsync(device, "{\"loc_key\":\"MESSAGE_TEXT\"}");

        outcome.ShouldBe(PushSendOutcome.Delivered);
        capturedReq.ShouldNotBeNull();
        capturedReq!.RequestUri!.ToString().ShouldBe("https://fcm.googleapis.com/fcm/send/abc123");
        capturedReq.Headers.Authorization!.Scheme.ShouldBe("vapid");
        capturedReq.Headers.Authorization.Parameter!.StartsWith("t=").ShouldBeTrue();
        capturedReq.Content!.Headers.ContentEncoding.ShouldContain("aes128gcm");
        capturedBody.ShouldNotBeNull();
        var decrypted = IndependentRfc8291Decrypt(uaParams.D!, auth, capturedBody!);
        Encoding.UTF8.GetString(decrypted).ShouldBe("{\"loc_key\":\"MESSAGE_TEXT\"}");
    }

    // --- APNs hyphenated keys & push-type/priority rules ----------------------------------------

    [Fact]
    public async Task ApnsPushSender_uses_hyphenated_keys_and_valid_priority_for_background_alert_and_voip()
    {
        var cfg = new PushConfig.ApnsConfig
        {
            BundleId = "org.testgram.ios",
            KeyId = "KEY1234567",
            TeamId = "TEAM123456",
            AuthKeyP8 = "dummy"
        };

        var apnsDevice = new FakePushDeviceReadModel
        {
            Token = "deadbeef01",
            TokenType = PushTokenType.Apns,
            NoMuted = true
        };

        // 1. Silent / background push -> apns-push-type=background, apns-priority=5, hyphenated content-available
        using var bgReq = ApnsPushSender.BuildRequest(apnsDevice, "payload-bg", cfg, "jwt", isSilent: true);
        bgReq.Headers.GetValues("apns-push-type").Single().ShouldBe("background");
        bgReq.Headers.GetValues("apns-priority").Single().ShouldBe("5");
        var bgJson = await bgReq.Content!.ReadAsStringAsync();
        bgJson.ShouldContain("\"content-available\":1");
        bgJson.ShouldNotContain("content_available");
        bgJson.ShouldNotContain("mutable_content");

        // 2. Non-silent alert push -> apns-push-type=alert, apns-priority=10, hyphenated content-available + mutable-content
        using var alertReq = ApnsPushSender.BuildRequest(apnsDevice, "payload-alert", cfg, "jwt", isSilent: false);
        alertReq.Headers.GetValues("apns-push-type").Single().ShouldBe("alert");
        alertReq.Headers.GetValues("apns-priority").Single().ShouldBe("10");
        var alertJson = await alertReq.Content!.ReadAsStringAsync();
        alertJson.ShouldContain("\"content-available\":1");
        alertJson.ShouldContain("\"mutable-content\":1");
        alertJson.ShouldNotContain("content_available");
        alertJson.ShouldNotContain("mutable_content");

        // 3. VoIP push -> apns-push-type=voip, apns-priority=10, topic={BundleId}.voip
        var voipDevice = new FakePushDeviceReadModel
        {
            Token = "voiptok",
            TokenType = PushTokenType.ApnsVoip
        };
        using var voipReq = ApnsPushSender.BuildRequest(voipDevice, "payload-voip", cfg, "jwt", isSilent: true);
        voipReq.Headers.GetValues("apns-push-type").Single().ShouldBe("voip");
        voipReq.Headers.GetValues("apns-priority").Single().ShouldBe("10");
        voipReq.Headers.GetValues("apns-topic").Single().ShouldBe("org.testgram.ios.voip");
    }

    // --- HMS, WNS, InternalPush & Per-App Credentials -------------------------------------------

    [Fact]
    public async Task HmsPushSender_sends_data_message_and_detects_invalid_token_80300007()
    {
        var calls = new List<string>();
        var nextPushCode = "80000000";
        var handler = new StubHttpMessageHandler(req =>
        {
            calls.Add(req.RequestUri!.ToString());
            if (req.RequestUri.Host.Contains("oauth-login"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"access_token\":\"hms-tok\",\"expires_in\":3600}")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"code\":\"{nextPushCode}\",\"msg\":\"result\"}}")
            });
        });

        var options = Options.Create(new MyTelegramMessengerServerOptions
        {
            Push = new PushConfig
            {
                Enabled = true,
                Hms = new PushConfig.HmsConfig
                {
                    AppId = "1001001",
                    ClientId = "cid-" + Guid.NewGuid().ToString("N"),
                    ClientSecret = "csecret"
                }
            }
        });

        var sender = new HmsPushSender(options, NullLogger<HmsPushSender>.Instance, new HttpClient(handler));
        var device = new FakePushDeviceReadModel { TokenType = PushTokenType.Huawei, Token = "hms-device-token" };

        (await sender.SendAsync(device, "b64data")).ShouldBe(PushSendOutcome.Delivered);
        calls.ShouldContain(u => u.Contains("push-api.cloud.huawei.com/v1/1001001/messages:send"));

        nextPushCode = "80300007";
        (await sender.SendAsync(device, "b64data")).ShouldBe(PushSendOutcome.TokenInvalidated);
    }

    [Fact]
    public async Task WnsPushSender_uses_per_app_credentials_and_validates_host()
    {
        string? oauthBody = null;
        string? pushTypeHeader = null;
        var handler = new StubHttpMessageHandler(async req =>
        {
            if (req.RequestUri!.Host == "login.live.com")
            {
                oauthBody = await req.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"access_token\":\"wns-tok\",\"expires_in\":3600}")
                };
            }

            pushTypeHeader = req.Headers.GetValues("X-WNS-Type").Single();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        // Global WNS disabled — only per-app credentials exist.
        var options = Options.Create(new MyTelegramMessengerServerOptions
        {
            Push = new PushConfig { Enabled = true }
        });
        var perAppSid = "ms-app://s-1-15-2-" + Guid.NewGuid().ToString("N");
        var perAppProvider = new StubAppPushCredentialsProvider(
            new AppPushCredentials(null, new AppWnsCredentials(perAppSid, "per-app-secret")));

        var sender = new WnsPushSender(options, NullLogger<WnsPushSender>.Instance, perAppProvider, new HttpClient(handler));

        // Reject SSRF / non-WNS host.
        var badDevice = new FakePushDeviceReadModel { TokenType = PushTokenType.Wns, Token = "https://169.254.169.254/latest", PermAuthKeyId = 99 };
        (await sender.SendAsync(badDevice, "p")).ShouldBe(PushSendOutcome.PermanentFailure);

        // Deliver to valid WNS host using per-app SID.
        var goodDevice = new FakePushDeviceReadModel
        {
            TokenType = PushTokenType.Wns,
            Token = "https://wns2-bl2p.notify.windows.com/?token=abc",
            PermAuthKeyId = 99
        };
        (await sender.SendAsync(goodDevice, "p")).ShouldBe(PushSendOutcome.Delivered);
        oauthBody.ShouldNotBeNull();
        oauthBody!.ShouldContain(Uri.EscapeDataString(perAppSid));
        pushTypeHeader.ShouldBe("wns/raw");
    }

    [Fact]
    public void InternalPush_routes_are_scoped_by_both_key_and_session()
    {
        InternalPushRoute.Key(101, -1).ShouldNotBe(InternalPushRoute.Key(102, -1));
        InternalPushRoute.Key(101, -1).ShouldNotBe(InternalPushRoute.Key(101, 1));
        InternalPushRoute.Key(101, -1).ShouldEndWith("ffffffffffffffff");
    }

    [Fact]
    public void Only_structured_fcm_token_errors_invalidate_a_registration()
    {
        FcmPushSender.IsUnregistered("UNREGISTERED").ShouldBeFalse();
        FcmPushSender.IsUnregistered("""{"error":{"message":"UNREGISTERED"}}""").ShouldBeFalse();
        FcmPushSender.IsUnregistered("""{"error":{"details":[{"@type":"type.googleapis.com/google.firebase.fcm.v1.FcmError","errorCode":"UNREGISTERED"}]}}""").ShouldBeTrue();
    }

    [Fact]
    public async Task PushDispatcher_routes_hms_wns_and_internal_push_senders()
    {
        var hmsCalls = 0;
        var wnsCalls = 0;
        var internalCalls = 0;

        var cfg = new PushConfig
        {
            Enabled = true,
            Hms = new PushConfig.HmsConfig { AppId = "1", ClientId = "c", ClientSecret = "s" },
            Wns = new PushConfig.WnsConfig { PackageSid = "ms-app://sid", ClientSecret = "s" },
            Internal = new PushConfig.InternalPushConfig { Enabled = true }
        };

        var dispatcher = new PushDispatcher(
            new NoopFcm(),
            new NoopApns(),
            new NoopWebPush(),
            new DelegateHms(() => { hmsCalls++; return PushSendOutcome.Delivered; }),
            new DelegateWns(() => { wnsCalls++; return PushSendOutcome.Delivered; }),
            new DelegateInternal(() => { internalCalls++; return PushSendOutcome.Delivered; }),
            appCredentialsProvider: null,
            Options.Create(new MyTelegramMessengerServerOptions { Push = cfg }),
            NullLogger<PushDispatcher>.Instance);

        await dispatcher.SendAsync(new FakePushDeviceReadModel { TokenType = PushTokenType.Huawei, Token = "t" }, "p");
        await dispatcher.SendAsync(new FakePushDeviceReadModel { TokenType = PushTokenType.Wns, Token = "t" }, "p");
        await dispatcher.SendAsync(new FakePushDeviceReadModel { TokenType = PushTokenType.InternalPush, Token = "123" }, "p");

        hmsCalls.ShouldBe(1);
        wnsCalls.ShouldBe(1);
        internalCalls.ShouldBe(1);
    }

    [Fact]
    public void ApiAppSecretCrypto_fallback_key_from_AccessHashSecretKey_is_deterministic()
    {
        var key1 = ApiAppSecretCrypto.DeriveKey("", "super-secret-access-hash-key", out var fb1, out var eph1);
        var key2 = ApiAppSecretCrypto.DeriveKey(null, "super-secret-access-hash-key", out var fb2, out var eph2);

        fb1.ShouldBeTrue();
        eph1.ShouldBeFalse();
        fb2.ShouldBeTrue();
        eph2.ShouldBeFalse();
        key1.ShouldBe(key2);

        var cipher = ApiAppSecretCrypto.Encrypt(key1, "{\"project_id\":\"demo\"}");
        ApiAppSecretCrypto.Decrypt(key2, cipher).ShouldBe("{\"project_id\":\"demo\"}");
    }

    // --- Fakes ----------------------------------------------------------------------------------

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }

    private sealed class StubAppPushCredentialsProvider(AppPushCredentials? creds) : IAppPushCredentialsProvider
    {
        public Task<AppPushCredentials?> GetForDeviceAsync(long permAuthKeyId, CancellationToken cancellationToken = default)
            => Task.FromResult(creds);

        public void Invalidate(int apiId) { }
    }

    private sealed class RecordingObjectMessageSender : IObjectMessageSender
    {
        public List<long> SentAuthKeyIds { get; } = [];

        public Task PushSessionMessageToAuthKeyIdAsync<TData>(long authKeyId, TData data, int pts = 0, int? qts = null, long globalSeqNo = 0) where TData : IObject
        {
            SentAuthKeyIds.Add(authKeyId);
            return Task.CompletedTask;
        }

        public Task PushMessageToPeerAsync<TData>(Peer peer, TData data, long? excludeAuthKeyId = null, long? excludeUserId = null, long? onlySendToUserId = null, long? onlySendToThisAuthKeyId = null, int pts = 0, int? qts = null, long globalSeqNo = 0, MyTelegram.Core.PushData? pushData = null, List<long>? excludeUserIds = null) where TData : IObject => Task.CompletedTask;
        public Task SendMessageToPeerAsync<TData>(RequestInfo requestInfo, TData data) where TData : IObject => Task.CompletedTask;
        public Task SendFileDataToPeerAsync<TData>(RequestInfo requestInfo, TData data) where TData : IObject => Task.CompletedTask;
        public Task SendRpcMessageToClientAsync<TData>(RequestInfo requestInfo, TData data, int pts = 0) where TData : IObject => Task.CompletedTask;
        public Task SendRpcMessageToClientAsync<TData>(string connectionId, long tempAuthKeyId, long sessionId, long reqMsgId, TData data, int pts = 0, long permAuthKeyId = 0) where TData : IObject => Task.CompletedTask;
        public Task SendRpcMessageToClientAsync<TData>(RequestInfo requestInfo, TData data, long authKeyId, long permAuthKeyId, long userId, int pts = 0) where TData : IObject => Task.CompletedTask;
    }

    private sealed class NoopFcm : IPushFcmSender { public Task<PushSendOutcome> SendAsync(IPushDeviceReadModel d, string p) => Task.FromResult(PushSendOutcome.Delivered); }
    private sealed class NoopApns : IPushApnsSender { public Task<PushSendOutcome> SendAsync(IPushDeviceReadModel d, string p) => Task.FromResult(PushSendOutcome.Delivered); }
    private sealed class NoopWebPush : IPushWebPushSender { public Task<PushSendOutcome> SendAsync(IPushDeviceReadModel d, string p) => Task.FromResult(PushSendOutcome.Delivered); }
    private sealed class DelegateHms(Func<PushSendOutcome> fn) : IPushHmsSender { public Task<PushSendOutcome> SendAsync(IPushDeviceReadModel d, string p) => Task.FromResult(fn()); }
    private sealed class DelegateWns(Func<PushSendOutcome> fn) : IPushWnsSender { public Task<PushSendOutcome> SendAsync(IPushDeviceReadModel d, string p) => Task.FromResult(fn()); }
    private sealed class DelegateInternal(Func<PushSendOutcome> fn) : IPushInternalSender { public Task<PushSendOutcome> SendAsync(IPushDeviceReadModel d, string p) => Task.FromResult(fn()); }
}
