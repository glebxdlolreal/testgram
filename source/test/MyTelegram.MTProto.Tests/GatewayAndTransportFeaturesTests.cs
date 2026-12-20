using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using MyTelegram.Abstractions;
using MyTelegram.Core;
using MyTelegram.GatewayServer.Configurations;
using MyTelegram.GatewayServer.EventHandlers;
using MyTelegram.GatewayServer.Middlewares;
using MyTelegram.GatewayServer.Serializers;
using MyTelegram.GatewayServer.Services;
using MyTelegram.LayerTranscoding.Schema;
using RedisDatabase = StackExchange.Redis.IDatabase;
using RedisMultiplexer = StackExchange.Redis.IConnectionMultiplexer;
using RedisKey = StackExchange.Redis.RedisKey;
using RedisValue = StackExchange.Redis.RedisValue;
using RedisCommandFlags = StackExchange.Redis.CommandFlags;
using RedisWhen = StackExchange.Redis.When;

namespace MyTelegram.MTProto.Tests;

public class GatewayAndTransportFeaturesTests
{
    private readonly AesHelper _aesHelper = new();

    private FirstPacketParser CreateFirstPacketParser() =>
        new(NullLogger<FirstPacketParser>.Instance, _aesHelper);

    private MtpMessageParser CreateMessageParser() =>
        new(
            NullLogger<MtpMessageParser>.Instance,
            new UnencryptedMessageParser(),
            new EncryptedMessageParser(),
            CreateFirstPacketParser(),
            _aesHelper);

    private MtpMessageEncoder CreateEncoder() =>
        new(_aesHelper, new MessageIdHelper(), NullLogger<MtpMessageEncoder>.Instance);

    private byte[] BuildObfuscatedNonce(uint protocolTag, short dcId = 2, byte[]? mtProxySecret16 = null)
    {
        var nonce = new byte[64];
        RandomNumberGenerator.Fill(nonce);
        // Ensure prefix doesn't accidentally match abridged/intermediate/full/HTTP.
        nonce[0] = 0x42;
        nonce[4] = 0x11;

        var rawSendKey = nonce.AsSpan(8, 32).ToArray();
        var sendIv = nonce.AsSpan(40, 16).ToArray();
        var sendKey = mtProxySecret16 is { Length: 16 }
            ? SHA256.HashData([.. rawSendKey, .. mtProxySecret16])
            : rawSendKey;

        BinaryPrimitives.WriteUInt32LittleEndian(nonce.AsSpan(56, 4), protocolTag);
        BinaryPrimitives.WriteInt16LittleEndian(nonce.AsSpan(60, 2), dcId);

        var encrypted = new byte[64];
        _aesHelper.CtrEncrypt(nonce, encrypted, sendKey, sendIv, 0);
        encrypted.AsSpan(56, 8).CopyTo(nonce.AsSpan(56, 8));
        return nonce;
    }

    // --- 1. Obfuscated Full Transport -----------------------------------------------------------

    [Fact]
    public void FirstPacketParser_detects_obfuscated_full_transport_and_roundtrips_frame()
    {
        var nonce = BuildObfuscatedNonce(protocolTag: 0x00000000u, dcId: 2);
        var parsed = CreateFirstPacketParser().Parse(nonce);

        parsed.ObfuscationEnabled.ShouldBeTrue();
        parsed.ProtocolType.ShouldBe(ProtocolType.Full);
        parsed.ProtocolBufferLength.ShouldBe(64);
        parsed.DcId.ShouldBe((short)2);

        // Now send an obfuscated Full frame (len + seqno=0 + encrypted payload + crc32) and parse it.
        var payload = new byte[40];
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(0, 8), 987654321L);
        RandomNumberGenerator.Fill(payload.AsSpan(8));

        var frameLen = 8 + payload.Length + 4;
        var plainFrame = new byte[frameLen];
        BinaryPrimitives.WriteInt32LittleEndian(plainFrame.AsSpan(0, 4), frameLen);
        BinaryPrimitives.WriteInt32LittleEndian(plainFrame.AsSpan(4, 4), 0);
        payload.CopyTo(plainFrame.AsSpan(8));
        var crc = Crc32.Compute(plainFrame.AsSpan(0, frameLen - 4));
        BinaryPrimitives.WriteUInt32LittleEndian(plainFrame.AsSpan(frameLen - 4, 4), crc);

        var obfsFrame = new byte[frameLen];
        _aesHelper.CtrEncrypt(plainFrame, obfsFrame, parsed.SendKey, parsed.SendIv, 64);

        var combined = new byte[64 + frameLen];
        nonce.CopyTo(combined, 0);
        obfsFrame.CopyTo(combined, 64);

        var clientData = new ClientData { ConnectionId = "obfs-full" };
        var seq = new ReadOnlySequence<byte>(combined);
        var parser = CreateMessageParser();
        parser.ProcessFirstUnencryptedPacket(ref seq, clientData);
        clientData.MtProtoType.ShouldBe(ProtocolType.Full);
        clientData.ObfuscationEnabled.ShouldBeTrue();

        parser.TryParse(ref seq, clientData, out var msg).ShouldBeTrue();
        msg.ShouldBeOfType<EncryptedMessage>().AuthKeyId.ShouldBe(987654321L);
        seq.IsEmpty.ShouldBeTrue();
    }

    // --- 2. MTProxy Secret Parsing & FakeTLS Handshake ------------------------------------------

    [Fact]
    public void MtProxySecret_parses_raw_dd_and_ee_fake_tls_secrets()
    {
        var keyHex = "0123456789abcdef0123456789abcdef";
        var domainHex = Convert.ToHexString(Encoding.UTF8.GetBytes("example.com")).ToLowerInvariant();

        MtProxySecret.TryParse(keyHex, out var raw).ShouldBeTrue();
        raw!.IsFakeTls.ShouldBeFalse();
        raw.RawSecret16.Length.ShouldBe(16);

        MtProxySecret.TryParse("dd" + keyHex, out var dd).ShouldBeTrue();
        dd!.IsFakeTls.ShouldBeFalse();
        dd.UseRandomPadding.ShouldBeTrue();

        MtProxySecret.TryParse("ee" + keyHex + domainHex, out var ee).ShouldBeTrue();
        ee!.IsFakeTls.ShouldBeTrue();
        ee.Domain.ShouldBe("example.com");
        ee.RawSecret16.ShouldBe(Convert.FromHexString(keyHex));
    }

    [Fact]
    public void FirstPacketParser_supports_mtproxy_secret_derived_obfuscation_keys()
    {
        var secret16 = Convert.FromHexString("0123456789abcdef0123456789abcdef");
        var nonce = BuildObfuscatedNonce(protocolTag: 0xdddddddd, dcId: 1, mtProxySecret16: secret16);

        var parsed = CreateFirstPacketParser().Parse(nonce, secret16);
        parsed.ObfuscationEnabled.ShouldBeTrue();
        parsed.ProtocolType.ShouldBe(ProtocolType.PaddedIntermediate);
        parsed.DcId.ShouldBe((short)1);
    }

    [Fact]
    public void FakeTlsHandshake_verifies_ClientHello_builds_TDLib_compatible_ServerHello_and_wraps_records()
    {
        var secret16 = RandomNumberGenerator.GetBytes(16);
        var now = DateTimeOffset.UtcNow;

        // Synthesize a valid FakeTLS ClientHello record (5-byte record hdr + 4-byte handshake hdr + 2-byte version + 32-byte random + session_id + padding).
        var sessionId = RandomNumberGenerator.GetBytes(32);
        var bodyLen = 2 + 32 + 1 + sessionId.Length + 4;
        var handshakeLen = 4 + bodyLen;
        var clientHello = new byte[5 + handshakeLen];
        clientHello[0] = 0x16;
        clientHello[1] = 0x03;
        clientHello[2] = 0x01;
        BinaryPrimitives.WriteUInt16BigEndian(clientHello.AsSpan(3, 2), (ushort)handshakeLen);
        clientHello[5] = 0x01; // ClientHello
        clientHello[6] = (byte)(bodyLen >> 16);
        clientHello[7] = (byte)(bodyLen >> 8);
        clientHello[8] = (byte)bodyLen;
        clientHello[9] = 0x03;
        clientHello[10] = 0x03;
        // offset 11..43 zeroed for HMAC
        clientHello[43] = (byte)sessionId.Length;
        sessionId.CopyTo(clientHello.AsSpan(44));

        var digest = HMACSHA256.HashData(secret16, clientHello);
        var tsBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(tsBytes, (uint)now.ToUnixTimeSeconds());
        for (var i = 0; i < 4; i++)
        {
            digest[28 + i] ^= tsBytes[i];
        }
        digest.CopyTo(clientHello.AsSpan(11, 32));

        // Verify ClientHello detection in FirstPacketParser.
        CreateFirstPacketParser().Parse(clientHello).IsFakeTlsClientHello.ShouldBeTrue();

        // Handle ClientHello.
        var ok = FakeTlsHandshake.TryHandleClientHello(
            clientHello, secret16, now, maxClockSkewSeconds: 300,
            out var consumed, out var serverResponse, out var needMore, out var error);

        ok.ShouldBeTrue(error);
        needMore.ShouldBeFalse();
        consumed.ShouldBe(clientHello.Length);
        serverResponse.ShouldNotBeNull();

        // Verify ServerHello using TDLib's exact TlsInit::wait_hello_response() algorithm:
        serverResponse![0..3].ShouldBe(new byte[] { 0x16, 0x03, 0x03 });
        var shLen = BinaryPrimitives.ReadUInt16BigEndian(serverResponse.AsSpan(3, 2));
        var afterSh = 5 + shLen;
        serverResponse[afterSh..(afterSh + 9)].ShouldBe(new byte[] { 0x14, 0x03, 0x03, 0x00, 0x01, 0x01, 0x17, 0x03, 0x03 });
        var appLen = BinaryPrimitives.ReadUInt16BigEndian(serverResponse.AsSpan(afterSh + 9, 2));
        serverResponse.Length.ShouldBe(afterSh + 11 + appLen);

        var serverRandom = serverResponse[11..43];
        var zeroedServer = (byte[])serverResponse.Clone();
        zeroedServer.AsSpan(11, 32).Clear();
        byte[] serverVerifyInput = [.. clientHello[11..43], .. zeroedServer];
        var expectedServerRandom = HMACSHA256.HashData(secret16, serverVerifyInput);
        serverRandom.ShouldBe(expectedServerRandom);

        // Reject tampered HMAC.
        var badHello = (byte[])clientHello.Clone();
        badHello[12] ^= 0xff;
        FakeTlsHandshake.TryHandleClientHello(
            badHello, secret16, now, 300, out _, out _, out _, out var badErr).ShouldBeFalse();
        badErr.ShouldNotBeNull();

        // Verify TLS ApplicationData wrap/unwrap round-trip across >16KB chunk boundary.
        var largeData = RandomNumberGenerator.GetBytes(20_000);
        var wrapped = new ArrayBufferWriter<byte>();
        FakeTlsHandshake.WrapTlsApplicationData(largeData, wrapped);

        var seq = new ReadOnlySequence<byte>(wrapped.WrittenMemory);
        var unwrapped = new ArrayBufferWriter<byte>();
        FakeTlsHandshake.UnwrapTlsRecords(ref seq, unwrapped).ShouldBe(20_000);
        seq.IsEmpty.ShouldBeTrue();
        unwrapped.WrittenSpan.ToArray().ShouldBe(largeData);
    }

    // --- 3. Quick ACK Tracker & Encoder ---------------------------------------------------------

    [Fact]
    public void QuickAck_tracker_and_encoder_emit_valid_ack_frames_and_reject_duplicates()
    {
        var tracker = new MtpQuickAckTracker();
        var token = 0x80010203u;

        tracker.OnRequested().ShouldBeTrue();
        tracker.TryAccept(token).ShouldBe(QuickAckAcceptResult.Accepted);
        tracker.TryAccept(token).ShouldBe(QuickAckAcceptResult.Duplicate);

        var encoder = CreateEncoder();
        var buf = new byte[MtpMessageEncoder.MaxQuickAckLength];

        var abridgedClient = new ClientData { MtProtoType = ProtocolType.Abridge, ConnectionId = "q1" };
        var lenA = encoder.EncodeQuickAck(abridgedClient, token, buf);
        lenA.ShouldBe(4);
        BinaryPrimitives.ReadUInt32BigEndian(buf).ShouldBe(token);

        var interClient = new ClientData { MtProtoType = ProtocolType.Intermediate, ConnectionId = "q2" };
        var lenI = encoder.EncodeQuickAck(interClient, token, buf);
        lenI.ShouldBe(4);
        BinaryPrimitives.ReadUInt32LittleEndian(buf).ShouldBe(token);

        var paddedClient = new ClientData { MtProtoType = ProtocolType.PaddedIntermediate, ConnectionId = "q3" };
        var lenP = encoder.EncodeQuickAck(paddedClient, token, buf);
        lenP.ShouldBeGreaterThanOrEqualTo(12);
        BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(4, 4)).ShouldBe(0xFFFFFFFFu);
        BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(8, 4)).ShouldBe(token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MtpMessageParser_IntermediateFrame_PropagatesQuickAckRequestedToEncryptedMessage(bool requestQuickAck)
    {
        var payload = new byte[40];
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(0, 8), 0x0102030405060708L);
        RandomNumberGenerator.Fill(payload.AsSpan(8));

        var rawLen = (uint)payload.Length | (requestQuickAck ? MtpQuickAckTracker.TokenFlag : 0u);
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), rawLen);
        payload.CopyTo(frame.AsSpan(4));

        var clientData = new ClientData
        {
            ConnectionId = "qa-inter",
            MtProtoType = ProtocolType.Intermediate,
            IsFirstPacketParsed = true
        };
        var seq = new ReadOnlySequence<byte>(frame);
        var parser = CreateMessageParser();

        parser.TryParse(ref seq, clientData, out var msg).ShouldBeTrue();
        var enc = msg.ShouldBeOfType<EncryptedMessage>();
        enc.AuthKeyId.ShouldBe(0x0102030405060708L);
        enc.QuickAckRequested.ShouldBe(requestQuickAck);
        seq.IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public async Task GatewaySerializers_AndQuickAckEventHandler_PreserveQuickAckFieldsAndDispatch()
    {
        // 1. Gateway EncryptedMessage serializer round-trips QuickAckRequested
        var encSerializer = new EncryptedMessageEventDataSerializer();
        var msgKey = RandomNumberGenerator.GetBytes(16);
        var encPayload = RandomNumberGenerator.GetBytes(32);
        var reqId = Guid.NewGuid();
        var originalEnc = new EncryptedMessage(
            AuthKeyId: 123456L,
            MsgKey: msgKey,
            EncryptedData: encPayload,
            ConnectionId: "gw-qa-1",
            ConnectionType: ConnectionType.Generic,
            DcId: 2,
            ClientIp: "127.0.0.1",
            RequestId: reqId,
            Date: 1765000000L,
            QuickAckRequested: true);

        var encWriter = new ArrayBufferWriter<byte>();
        encSerializer.Serialize(encWriter, originalEnc);
        var restoredEnc = encSerializer.Deserialize(encWriter.WrittenMemory);
        using var _ = restoredEnc.MemoryOwner;
        restoredEnc.QuickAckRequested.ShouldBeTrue();
        restoredEnc.AuthKeyId.ShouldBe(123456L);
        restoredEnc.MsgKey.ToArray().ShouldBe(msgKey);
        restoredEnc.EncryptedData.ToArray().ShouldBe(encPayload);

        // 2. Gateway QuickAckEvent serializer round-trips QuickAckEvent
        var qaSerializer = new QuickAckEventEventDataSerializer();
        var qaEvent = new QuickAckEvent(AuthKeyId: 123456L, ConnectionId: "gw-qa-1", QuickAckToken: 0x80123456u);
        var qaWriter = new ArrayBufferWriter<byte>();
        qaSerializer.Serialize(qaWriter, qaEvent);
        qaSerializer.Deserialize(qaWriter.WrittenMemory).ShouldBe(qaEvent);

        // 3. QuickAckEventHandler forwards QuickAckEvent to IClientDataSender
        var captured = new List<QuickAckEvent>();
        var sender = new CapturingClientDataSender(captured);
        var handler = new QuickAckEventHandler(sender);
        await handler.HandleEventAsync(qaEvent);
        captured.ShouldHaveSingleItem().ShouldBe(qaEvent);
    }

    // --- 4. MtProtoHttpMiddleware (POST /api, /apiw1, /api_test + http_wait) --------------------

    [Theory]
    [InlineData("/api")]
    [InlineData("/apiw1")]
    [InlineData("/api_test")]
    public async Task MtProtoHttpMiddleware_handles_unencrypted_post_on_supported_paths(string path)
    {
        var clientManager = new ClientManager();
        var sessionStore = new MtProtoHttpSessionStore();
        var messageIdHelper = new MessageIdHelper();

        var dispatcher = new DelegateDispatcher(msg =>
        {
            msg.ShouldBeOfType<UnencryptedMessage>();
            clientManager.TryGetClientData(msg.ConnectionId, out var cd).ShouldBeTrue();
            cd!.TryEnqueueOutbound(
                new OutboundMessageItem(new UnencryptedMessageResponse(0, new byte[] { 1, 2, 3, 4 }, msg.ConnectionId, 0)),
                out _).ShouldBeTrue();
            return Task.CompletedTask;
        });

        var middleware = new MtProtoHttpMiddleware(
            new UnencryptedMessageParser(),
            new EncryptedMessageParser(),
            dispatcher,
            clientManager,
            sessionStore,
            messageIdHelper,
            Options.Create(new MyTelegramGatewayServerOption { ThisDcId = 2, HttpWaitTimeoutMs = 5000 }),
            Mock.Of<IGatewayKeyGuard>(),
            NullLogger<MtProtoHttpMiddleware>.Instance);

        var reqBody = new byte[20 + 8];
        BinaryPrimitives.WriteInt64LittleEndian(reqBody.AsSpan(0, 8), 0); // unencrypted
        BinaryPrimitives.WriteInt64LittleEndian(reqBody.AsSpan(8, 8), 100);
        BinaryPrimitives.WriteInt32LittleEndian(reqBody.AsSpan(16, 4), 8);

        var ctx = new DefaultHttpContext();
        ctx.Request.Method = HttpMethods.Post;
        ctx.Request.Path = path;
        ctx.Request.Body = new MemoryStream(reqBody);
        ctx.Request.ContentLength = reqBody.Length;
        var respStream = new MemoryStream();
        ctx.Response.Body = respStream;

        await middleware.InvokeAsync(ctx, _ => Task.CompletedTask);

        ctx.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
        ctx.Response.ContentType.ShouldBe("application/octet-stream");
        var respBytes = respStream.ToArray();
        respBytes.Length.ShouldBe(20 + 4);
        BinaryPrimitives.ReadInt64LittleEndian(respBytes.AsSpan(0, 8)).ShouldBe(0L);
        BinaryPrimitives.ReadInt32LittleEndian(respBytes.AsSpan(16, 4)).ShouldBe(4);
        respBytes[20..24].ShouldBe(new byte[] { 1, 2, 3, 4 });
    }

    [Fact]
    public async Task MtProtoHttpMiddleware_delivers_buffered_http_wait_encrypted_responses()
    {
        var clientManager = new ClientManager();
        var sessionStore = new MtProtoHttpSessionStore();
        var authKeyId = 0x1122334455667788L;

        // Pre-register HTTP session and enqueue an async pushed update before the http_wait POST arrives.
        sessionStore.RegisterAuthKey(authKeyId);
        var pushedPayload = new byte[40];
        BinaryPrimitives.WriteInt64LittleEndian(pushedPayload.AsSpan(0, 8), authKeyId);
        pushedPayload[39] = 0xAB;
        sessionStore.TryEnqueue(authKeyId, new EncryptedMessageResponse(authKeyId, pushedPayload, "prev-conn", 0)).ShouldBeTrue();

        var middleware = new MtProtoHttpMiddleware(
            new UnencryptedMessageParser(),
            new EncryptedMessageParser(),
            new DelegateDispatcher(_ => Task.CompletedTask),
            clientManager,
            sessionStore,
            new MessageIdHelper(),
            Options.Create(new MyTelegramGatewayServerOption { ThisDcId = 2, HttpWaitTimeoutMs = 5000 }),
            Mock.Of<IGatewayKeyGuard>(),
            NullLogger<MtProtoHttpMiddleware>.Instance);

        var reqBody = new byte[40];
        BinaryPrimitives.WriteInt64LittleEndian(reqBody.AsSpan(0, 8), authKeyId);

        var ctx = new DefaultHttpContext();
        ctx.Request.Method = HttpMethods.Post;
        ctx.Request.Path = "/api";
        ctx.Request.Body = new MemoryStream(reqBody);
        ctx.Request.ContentLength = reqBody.Length;
        var respStream = new MemoryStream();
        ctx.Response.Body = respStream;

        await middleware.InvokeAsync(ctx, _ => Task.CompletedTask);

        ctx.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
        respStream.ToArray().ShouldBe(pushedPayload);
    }

    [Theory]
    [InlineData(SocketError.ConnectionReset)]
    [InlineData(SocketError.TimedOut)]
    public async Task MtpConnectionHandler_handles_peer_disconnect(SocketError error)
    {
        var logs = new List<(LogLevel Level, EventId EventId)>();
        var logger = new CapturingLogger<MtpConnectionHandler>(logs);
        var lifetime = new StubHostApplicationLifetime();
        var disconnectedQueue = new NoopQueueProcessor<ClientDisconnectedEvent>();

        var handler = new MtpConnectionHandler(
            new ClientManager(),
            CreateMessageParser(),
            new DelegateDispatcher(_ => Task.CompletedTask),
            logger,
            new CapturingClientDataSender([]),
            lifetime,
            disconnectedQueue,
            Options.Create(new MyTelegramGatewayServerOption { ThisDcId = 2 }));

        var socketError = new SocketException((int)error);
        var connection = new ResettingConnectionContext(error == SocketError.ConnectionReset
            ? new ConnectionResetException("Connection reset by peer", socketError)
            : socketError);

        await handler.OnConnectedAsync(connection);

        logs.ShouldNotContain(l => l.Level >= LogLevel.Error);
        logs.ShouldContain(l => l.Level == LogLevel.Debug && l.EventId.Name == "ConnectionResetByPeer");
    }

    [Fact]
    public async Task MtpConnectionHandler_wakes_pending_read_when_send_worker_stops()
    {
        using var stopping = new CancellationTokenSource();
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.SetupGet(x => x.ApplicationStopping).Returns(stopping.Token);
        var logs = new List<(LogLevel Level, EventId EventId)>();
        var handler = new MtpConnectionHandler(
            new ClientManager(), CreateMessageParser(), new DelegateDispatcher(_ => Task.CompletedTask),
            new CapturingLogger<MtpConnectionHandler>(logs), new CapturingClientDataSender([]),
            lifetime.Object, new NoopQueueProcessor<ClientDisconnectedEvent>(),
            Options.Create(new MyTelegramGatewayServerOption { ThisDcId = 2 }));

        // Simulate a transport that only responds to explicit CancelPendingRead.
        var pipe = new Pipe();
        var reader = new Mock<PipeReader>();
        reader.Setup(x => x.ReadAsync(It.IsAny<CancellationToken>()))
            .Returns(() => pipe.Reader.ReadAsync());
        reader.Setup(x => x.CancelPendingRead()).Callback(pipe.Reader.CancelPendingRead);
        var transport = new Mock<IDuplexPipe>();
        transport.SetupGet(x => x.Input).Returns(reader.Object);
        transport.SetupGet(x => x.Output).Returns(new Pipe().Writer);
        var connection = new DefaultConnectionContext { Transport = transport.Object };

        var processing = handler.OnConnectedAsync(connection);
        reader.Verify(x => x.ReadAsync(It.IsAny<CancellationToken>()), Times.Once);
        stopping.Cancel();
        await processing.WaitAsync(TimeSpan.FromSeconds(3));

        logs.ShouldNotContain(l => l.Level >= LogLevel.Error);
        reader.Verify(x => x.CancelPendingRead(), Times.Once);
    }

    private sealed class CapturingLogger<T>(List<(LogLevel Level, EventId EventId)> logs) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            logs.Add((logLevel, eventId));
    }

    private sealed class StubHostApplicationLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private sealed class NoopQueueProcessor<T> : IMessageQueueProcessor<T>
    {
        public void Enqueue(T message, long key) { }
        public Task ProcessAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ResettingPipeReader(Exception exception) : PipeReader
    {
        public override bool TryRead(out ReadResult result) { result = default; return false; }
        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) => ValueTask.FromException<ReadResult>(exception);
        public override void AdvanceTo(SequencePosition consumed) { }
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
    }

    private sealed class ResettingConnectionContext(Exception readException) : ConnectionContext
    {
        private readonly Pipe _outPipe = new();
        public override string ConnectionId { get; set; } = "reset-test-conn";
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override IDictionary<object, object?> Items { get; set; } = new Dictionary<object, object?>();
        public override IDuplexPipe Transport { get; set; } = new DuplexPipePair(new ResettingPipeReader(readException), new Pipe().Writer);
        public override EndPoint? RemoteEndPoint { get; set; } = new IPEndPoint(IPAddress.Loopback, 12345);
        public override EndPoint? LocalEndPoint { get; set; } = new IPEndPoint(IPAddress.Loopback, 443);

        private sealed class DuplexPipePair(PipeReader input, PipeWriter output) : IDuplexPipe
        {
            public PipeReader Input { get; } = input;
            public PipeWriter Output { get; } = output;
        }
    }

    private sealed class DelegateDispatcher(Func<IMtpMessage, Task> onDispatch) : IMtpMessageDispatcher
    {
        public Task DispatchAsync(IMtpMessage message) => onDispatch(message);
    }

    [Fact]
    public async Task GatewayAuthKeyAndLayerStore_CachesUnknownLayerMiss_AndClearsOnSetLayer()
    {
        var redisGets = 0;
        var dbMock = new Mock<RedisDatabase>();
        dbMock.Setup(d => d.StringGetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisCommandFlags>()))
            .ReturnsAsync(() =>
            {
                Interlocked.Increment(ref redisGets);
                return RedisValue.Null;
            });
        dbMock.Setup(d => d.StringSetAsync(
                It.IsAny<RedisKey>(),
                It.IsAny<RedisValue>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<bool>(),
                It.IsAny<RedisWhen>(),
                It.IsAny<RedisCommandFlags>()))
            .ReturnsAsync(true);

        var muxMock = new Mock<RedisMultiplexer>();
        muxMock.Setup(m => m.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(dbMock.Object);

        var registry = new TlLayerRegistry();
        var store = new GatewayAuthKeyAndLayerStore(
            registry,
            Options.Create(new MyTelegramGatewayServerOption()),
            NullLogger<GatewayAuthKeyAndLayerStore>.Instance,
            redis: muxMock.Object,
            readModelDatabase: null);

        const long mediaTempAuthKeyId = 777_888_999L;

        // First lookup hits Redis once and caches the healthy miss.
        (await store.GetLayerAsync(mediaTempAuthKeyId, 0)).ShouldBeNull();
        redisGets.ShouldBe(1);

        // Repeated inbound/outbound media chunk checks must NOT hit Redis again.
        for (var i = 0; i < 10; i++)
        {
            (await store.GetLayerAsync(mediaTempAuthKeyId, 12345L)).ShouldBeNull();
            (await store.MayRequireEgressTranscodingAsync(mediaTempAuthKeyId)).ShouldBeFalse();
        }
        redisGets.ShouldBe(1);

        // Once invokeWithLayer sets a non-canonical layer, the negative cache entry is immediately evicted.
        await store.SetLayerAsync(mediaTempAuthKeyId, 12345L, 224);
        (await store.GetLayerAsync(mediaTempAuthKeyId, 12345L)).ShouldBe(224);
        (await store.MayRequireEgressTranscodingAsync(mediaTempAuthKeyId)).ShouldBeTrue();
    }

    private sealed class CapturingClientDataSender(List<QuickAckEvent> capturedQuickAcks) : IClientDataSender
    {
        public Task SendAsync(ReadOnlyMemory<byte> data, MyTelegram.GatewayServer.Services.ClientData clientData) => Task.CompletedTask;
        public Task SendAsync(UnencryptedMessageResponse data) => Task.CompletedTask;
        public Task SendAsync(EncryptedMessageResponse data) => Task.CompletedTask;
        public Task SendAsync(QuickAckEvent data)
        {
            capturedQuickAcks.Add(data);
            return Task.CompletedTask;
        }
        public int EncodeData(EncryptedMessageResponse data, MyTelegram.GatewayServer.Services.ClientData d, Memory<byte> encodedBytes) => 0;
        public int EncodeData(UnencryptedMessageResponse data, MyTelegram.GatewayServer.Services.ClientData d, Memory<byte> encodedBytes) => 0;
        public int EncodeQuickAck(MyTelegram.GatewayServer.Services.ClientData d, uint quickAckToken, Span<byte> encodedBytes) => 0;
        public int GetEncodedDataMaxLength(int messageDataLength) => messageDataLength;
    }
}
