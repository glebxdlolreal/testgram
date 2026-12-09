using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MyTelegram.Abstractions;
using MyTelegram.AuthServer.EventHandlers;
using MyTelegram.AuthServer.Handlers;
using MyTelegram.EventBus;
using MyTelegram.Services.Services;

namespace MyTelegram.AuthServer.Tests;

/// <summary>
/// Regression tests for Track 1 AuthServer fixes:
/// - Step2Helper DC / ExpiresIn extraction for TPQInnerDataDc, TPQInnerDataTemp, TPQInnerDataTempDc
/// - Step3Helper dh_gen_retry on auth_key_id collision or zero auth_key_id
/// - SetClientDhParamsHandler logging dto.AuthKeyId instead of 0
/// - UnencryptedMessageHandler delayed ResPQ delivery without unawaited ContinueWith
/// </summary>
public class Track1AuthServerFixesTests
{
    [Fact]
    public async Task Step2Helper_ExtractsDcId_ForTPQInnerDataDc()
    {
        var ctx = new HandshakeTestContext();
        var (nonce, serverNonce, newNonce) = await SeedStep1Async(ctx);

        var inner = new TPQInnerDataDc
        {
            Pq = AuthConsts.Pq,
            P = AuthConsts.P,
            Q = AuthConsts.Q,
            Nonce = nonce,
            ServerNonce = serverNonce,
            NewNonce = newNonce,
            Dc = 2
        };

        var request = BuildReqDhParams(ctx, nonce, serverNonce, inner);
        var output = await ctx.Step2.GetServerDhParamsAsync(request);

        output.ServerDhParams.ShouldBeOfType<TServerDHParamsOk>();
        var cached = await ctx.Cache.GetAsync(AuthCacheItem.GetCacheKey(serverNonce));
        cached.ShouldNotBeNull();
        cached.IsPermanent.ShouldBeTrue();
        cached.DcId.ShouldBe(2);
        cached.ExpiresIn.ShouldBeNull();
    }

    [Fact]
    public async Task Step2Helper_ExtractsExpiresIn_ForTPQInnerDataTemp()
    {
        var ctx = new HandshakeTestContext();
        var (nonce, serverNonce, newNonce) = await SeedStep1Async(ctx);

        var inner = new TPQInnerDataTemp
        {
            Pq = AuthConsts.Pq,
            P = AuthConsts.P,
            Q = AuthConsts.Q,
            Nonce = nonce,
            ServerNonce = serverNonce,
            NewNonce = newNonce,
            ExpiresIn = 86400
        };

        var request = BuildReqDhParams(ctx, nonce, serverNonce, inner);
        var output = await ctx.Step2.GetServerDhParamsAsync(request);

        output.ServerDhParams.ShouldBeOfType<TServerDHParamsOk>();
        var cached = await ctx.Cache.GetAsync(AuthCacheItem.GetCacheKey(serverNonce));
        cached.ShouldNotBeNull();
        cached.IsPermanent.ShouldBeFalse();
        cached.DcId.ShouldBeNull();
        cached.ExpiresIn.ShouldBe(86400);
    }

    [Fact]
    public async Task Step2Helper_ExtractsDcIdAndExpiresIn_ForTPQInnerDataTempDc()
    {
        var ctx = new HandshakeTestContext();
        var (nonce, serverNonce, newNonce) = await SeedStep1Async(ctx);

        var inner = new TPQInnerDataTempDc
        {
            Pq = AuthConsts.Pq,
            P = AuthConsts.P,
            Q = AuthConsts.Q,
            Nonce = nonce,
            ServerNonce = serverNonce,
            NewNonce = newNonce,
            Dc = 4,
            ExpiresIn = 43200
        };

        var request = BuildReqDhParams(ctx, nonce, serverNonce, inner);
        var output = await ctx.Step2.GetServerDhParamsAsync(request);

        output.ServerDhParams.ShouldBeOfType<TServerDHParamsOk>();
        var cached = await ctx.Cache.GetAsync(AuthCacheItem.GetCacheKey(serverNonce));
        cached.ShouldNotBeNull();
        cached.IsPermanent.ShouldBeFalse();
        cached.DcId.ShouldBe(4);
        cached.ExpiresIn.ShouldBe(43200);
    }

    [Fact]
    public async Task Step3Helper_ReturnsDhGenRetry_WhenAuthKeyIdCollidesInCache()
    {
        var ctx = new HandshakeTestContext();
        var state = ctx.SeedPostStep2State();
        var gb = GoodGb();

        // Pre-compute the exact auth_key_id that Step3Helper will derive so we can seed a collision.
        var authKeyBytes = BigInteger
            .ModPow(gb.ToBigEndianBigInteger(), state.A.ToBigEndianBigInteger(), AuthConsts.DhPrime)
            .ToByteArray(true, true)
            .ToBytes256();
        var authKeyIdHelper = new AuthKeyIdHelper();
        var collidingKeyId = authKeyIdHelper.GetAuthKeyId(authKeyBytes);

        var authKeyCache = new HandshakeTestContext.InMemoryCacheManager<AuthKeyCacheItem>();
        await authKeyCache.SetAsync(
            AuthKeyCacheItem.GetCacheKey(collidingKeyId),
            new AuthKeyCacheItem(new byte[256], 1L, true));

        var step3 = new Step3Helper(
            ctx.AesHelper,
            new HashHelper(),
            ctx.MtpHelper,
            NullLogger<Step3Helper>.Instance,
            authKeyIdHelper,
            ctx.Cache,
            authKeyCache);

        var result = await step3.SetClientDhParamsAnswerAsync(ctx.BuildSetClientDhParams(state, gb));

        result.Rejected.ShouldBeTrue();
        result.AuthKeyId.ShouldBe(0);
        result.AuthKey.ShouldBeEmpty();
        var retry = result.SetClientDhParamsAnswer.ShouldBeOfType<TDhGenRetry>();
        retry.Nonce.ShouldBe(state.Nonce);
        retry.ServerNonce.ShouldBe(state.ServerNonce);
        retry.NewNonceHash2.Length.ShouldBe(16);

        // Verify new_nonce_hash2 matches SHA1(new_nonce + 0x02 + SHA1(auth_key)[0..8])[4..20].
        var expectedAux = SHA1.HashData(authKeyBytes)[..8];
        var expectedHash2 = SHA1.HashData([.. state.NewNonce, 2, .. expectedAux])[4..];
        retry.NewNonceHash2.ShouldBe(expectedHash2);
    }

    [Fact]
    public async Task Step3Helper_ReturnsDhGenRetry_WhenAuthKeyIdIsZero()
    {
        var ctx = new HandshakeTestContext();
        var state = ctx.SeedPostStep2State();
        var gb = GoodGb();

        var step3 = new Step3Helper(
            ctx.AesHelper,
            new HashHelper(),
            ctx.MtpHelper,
            NullLogger<Step3Helper>.Instance,
            new FixedAuthKeyIdHelper(0L),
            ctx.Cache);

        var result = await step3.SetClientDhParamsAnswerAsync(ctx.BuildSetClientDhParams(state, gb));

        result.Rejected.ShouldBeTrue();
        result.AuthKeyId.ShouldBe(0);
        result.SetClientDhParamsAnswer.ShouldBeOfType<TDhGenRetry>();
    }

    [Fact]
    public async Task SetClientDhParamsHandler_LogsDerivedDtoAuthKeyId_NotZeroInputAuthKeyId()
    {
        const long derivedAuthKeyId = 0x1122334455667788L;
        var expectedOutput = new Step3Output(
            derivedAuthKeyId,
            RandomNumberGenerator.GetBytes(256),
            999L,
            IsPermanent: false,
            new TDhGenOk
            {
                Nonce = new byte[16],
                ServerNonce = new byte[16],
                NewNonceHash1 = new byte[16]
            },
            DcId: 2,
            Rejected: false,
            ExpiresIn: 3600);

        var logger = new CapturingLogger<SetClientDhParamsHandler>();
        var authKeyCache = new HandshakeTestContext.InMemoryCacheManager<AuthKeyCacheItem>();
        var eventBus = new CapturingEventBus();
        var handler = new SetClientDhParamsHandler(
            new StubStep3Helper(expectedOutput),
            logger,
            authKeyCache,
            eventBus);

        var input = new RequestInput(
            ConnectionId: "conn-1",
            ConnectionType: ConnectionType.Generic,
            RequestId: Guid.NewGuid(),
            ObjectId: 0xf5045f1f,
            ReqMsgId: 777L,
            SeqNumber: 0,
            UserId: 0,
            AuthKeyId: 0L, // Unencrypted handshake input always has AuthKeyId == 0
            PermAuthKeyId: 0L,
            Layer: 0,
            Date: 0,
            DeviceType: DeviceType.Unknown,
            ClientIp: "127.0.0.1",
            SessionId: 0,
            AccessHashKeyId: 0);

        var result = await handler.HandleAsync(input, new RequestSetClientDHParams
        {
            Nonce = new byte[16],
            ServerNonce = new byte[16],
            EncryptedData = []
        });

        result.ShouldBeOfType<TDhGenOk>();
        logger.Messages.ShouldContain(m => m.Contains($"{derivedAuthKeyId:x2}", StringComparison.OrdinalIgnoreCase));
        (await authKeyCache.GetAsync(AuthKeyCacheItem.GetCacheKey(derivedAuthKeyId))).ShouldNotBeNull();
        eventBus.Published.OfType<AuthKeyCreatedIntegrationEvent>().Count().ShouldBe(1);
    }

    [Fact]
    public async Task SetClientDhParamsHandler_DoesNotCacheOrPublish_WhenStep3RejectedWithRetry()
    {
        var rejectedOutput = new Step3Output(
            0L,
            [],
            0L,
            IsPermanent: true,
            new TDhGenRetry
            {
                Nonce = new byte[16],
                ServerNonce = new byte[16],
                NewNonceHash2 = new byte[16]
            },
            DcId: null,
            Rejected: true);

        var authKeyCache = new HandshakeTestContext.InMemoryCacheManager<AuthKeyCacheItem>();
        var eventBus = new CapturingEventBus();
        var handler = new SetClientDhParamsHandler(
            new StubStep3Helper(rejectedOutput),
            NullLogger<SetClientDhParamsHandler>.Instance,
            authKeyCache,
            eventBus);

        var input = new RequestInput("conn-2", ConnectionType.Generic, Guid.NewGuid(), 0xf5045f1f, 888L,
            0, 0, 0L, 0L, 0, 0, DeviceType.Unknown, "127.0.0.1", 0, 0);

        var result = await handler.HandleAsync(input, new RequestSetClientDHParams
        {
            Nonce = new byte[16],
            ServerNonce = new byte[16],
            EncryptedData = []
        });

        result.ShouldBeOfType<TDhGenRetry>();
        eventBus.Published.ShouldBeEmpty();
    }

    [Fact]
    public async Task UnencryptedMessageHandler_DeliversDelayedResPq_AndCoalescesRapidDuplicates()
    {
        var resPq1 = new TResPQ
        {
            Nonce = RandomNumberGenerator.GetBytes(16),
            ServerNonce = RandomNumberGenerator.GetBytes(16),
            Pq = AuthConsts.Pq,
            ServerPublicKeyFingerprints = [12345L]
        };
        var resPq2 = new TResPQ
        {
            Nonce = RandomNumberGenerator.GetBytes(16),
            ServerNonce = RandomNumberGenerator.GetBytes(16),
            Pq = AuthConsts.Pq,
            ServerPublicKeyFingerprints = [67890L]
        };

        var callCount = 0;
        var fakeHandler = new DelegateObjectHandler((_, _) =>
        {
            var current = Interlocked.Increment(ref callCount);
            return Task.FromResult<IObject>(current == 1 ? resPq1 : resPq2);
        });

        var eventBus = new CapturingEventBus();
        var options = new StaticOptionsMonitor<MyTelegramAuthServerOptions>(new MyTelegramAuthServerOptions
        {
            AuthStep1DelayMs = 40
        });
        var logger = new CapturingLogger<UnencryptedMessageHandler>();
        var sut = new UnencryptedMessageHandler(
            logger,
            new SingleHandlerHelper(0xbe7e8ef1, fakeHandler),
            eventBus,
            options,
            new AllowAllRateLimiter());

        var reqBytes = new RequestReqPqMulti { Nonce = RandomNumberGenerator.GetBytes(16) }.ToBytes();
        var connId = $"coalesce-{Guid.NewGuid():N}";
        await sut.HandleEventAsync(new UnencryptedMessage(0, "127.0.0.1", connId, ConnectionType.Generic, 1,
            reqBytes, reqBytes.Length, 1001L, 0xbe7e8ef1, Guid.NewGuid(), 1));
        await sut.HandleEventAsync(new UnencryptedMessage(0, "127.0.0.1", connId, ConnectionType.Generic, 1,
            reqBytes, reqBytes.Length, 1002L, 0xbe7e8ef1, Guid.NewGuid(), 2));

        // Wait for the delayed async dispatch to complete.
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (eventBus.Published.OfType<UnencryptedMessageResponse>().Count() == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(15);
        }

        // Wait a bit more so the second timer also fires and confirms deduplication.
        await Task.Delay(80);

        var responses = eventBus.Published.OfType<UnencryptedMessageResponse>().ToList();
        responses.Count.ShouldBe(1);
        var decoded = responses[0].Data.ToTObject<TResPQ>();
        decoded.ServerPublicKeyFingerprints.ShouldContain(67890L);
    }

    [Fact]
    public async Task UnencryptedMessageHandler_CatchesAndLogsExceptionsInDelayedStep1Publish()
    {
        var resPq = new TResPQ
        {
            Nonce = RandomNumberGenerator.GetBytes(16),
            ServerNonce = RandomNumberGenerator.GetBytes(16),
            Pq = AuthConsts.Pq,
            ServerPublicKeyFingerprints = [111L]
        };

        var fakeHandler = new DelegateObjectHandler((_, _) => Task.FromResult<IObject>(resPq));
        var failingBus = new ThrowingEventBus();
        var options = new StaticOptionsMonitor<MyTelegramAuthServerOptions>(new MyTelegramAuthServerOptions
        {
            AuthStep1DelayMs = 10
        });
        var logger = new CapturingLogger<UnencryptedMessageHandler>();
        var sut = new UnencryptedMessageHandler(
            logger,
            new SingleHandlerHelper(0xbe7e8ef1, fakeHandler),
            failingBus,
            options,
            new AllowAllRateLimiter());

        var reqBytes = new RequestReqPqMulti { Nonce = RandomNumberGenerator.GetBytes(16) }.ToBytes();
        await sut.HandleEventAsync(new UnencryptedMessage(0, "127.0.0.1", $"err-{Guid.NewGuid():N}", ConnectionType.Generic, 1,
            reqBytes, reqBytes.Length, 2001L, 0xbe7e8ef1, Guid.NewGuid(), 1));

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!logger.Messages.Any(m => m.Contains("delayed step-1 ResPQ")) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(15);
        }

        logger.Messages.ShouldContain(m => m.Contains("delayed step-1 ResPQ"));
    }

    private static async Task<(byte[] Nonce, byte[] ServerNonce, byte[] NewNonce)> SeedStep1Async(
        HandshakeTestContext ctx)
    {
        var nonce = RandomNumberGenerator.GetBytes(16);
        var serverNonce = RandomNumberGenerator.GetBytes(16);
        var newNonce = RandomNumberGenerator.GetBytes(32);

        await ctx.Cache.SetAsync(
            AuthCacheItem.GetCacheKey(serverNonce),
            new AuthCacheItem(nonce, serverNonce, AuthConsts.P, AuthConsts.Q, false));

        return (nonce, serverNonce, newNonce);
    }

    private static RequestReqDHParams BuildReqDhParams(
        HandshakeTestContext ctx,
        byte[] nonce,
        byte[] serverNonce,
        IPQInnerData innerData)
    {
        using var writer = new ArrayPoolBufferWriter<byte>();
        innerData.Serialize(writer);
        return ctx.BuildReqDhParamsWithRawInnerData(nonce, serverNonce, writer.WrittenSpan.ToArray());
    }

    private static byte[] GoodGb()
    {
        var b = RandomNumberGenerator.GetBytes(256).ToBigEndianBigInteger();
        return BigInteger.ModPow(AuthConsts.G3, b, AuthConsts.DhPrime).ToByteArray(true, true);
    }

    private sealed class FixedAuthKeyIdHelper(long value) : IAuthKeyIdHelper
    {
        public long GetAuthKeyId(ReadOnlyMemory<byte> authKey) => value;
    }

    private sealed class StubStep3Helper(Step3Output output) : IStep3Helper
    {
        public Task<Step3Output> SetClientDhParamsAnswerAsync(RequestSetClientDHParams req) =>
            Task.FromResult(output);
    }

    private sealed class CapturingEventBus : IEventBus
    {
        public List<object> Published { get; } = [];

        public Task PublishAsync<TEventData>(TEventData eventData, string? eventType = null) where TEventData : class
        {
            lock (Published)
            {
                Published.Add(eventData);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingEventBus : IEventBus
    {
        public Task PublishAsync<TEventData>(TEventData eventData, string? eventType = null) where TEventData : class =>
            Task.FromException(new InvalidOperationException("Simulated bus failure"));
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Messages)
            {
                Messages.Add(formatter(state, exception));
            }
        }
    }

    private sealed class DelegateObjectHandler(Func<IRequestInput, IObject, Task<IObject>> fn) : IObjectHandler
    {
        public Task<IObject> HandleAsync(IRequestInput request, IObject obj) => fn(request, obj);
    }

    private sealed class SingleHandlerHelper(uint objectId, IObjectHandler handler) : IHandlerHelper
    {
        public void InitAllHandlers() { }

        public bool TryGetHandler(uint id, [NotNullWhen(true)] out IObjectHandler? result)
        {
            if (id == objectId)
            {
                result = handler;
                return true;
            }

            result = null;
            return false;
        }

        public bool TryGetHandlerName(uint id, [NotNullWhen(true)] out string? handlerName)
        {
            handlerName = id == objectId ? "FakeHandler" : null;
            return handlerName != null;
        }

        public bool TryGetHandlerShortName(uint id, [NotNullWhen(true)] out string? handlerShortName) =>
            TryGetHandlerName(id, out handlerShortName);

        public string GetHandlerFullName(IObject requestData) => "FakeHandler";
    }

    private sealed class AllowAllRateLimiter : IHandshakeRateLimiter
    {
        public bool TryAcquire(string key) => true;
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
