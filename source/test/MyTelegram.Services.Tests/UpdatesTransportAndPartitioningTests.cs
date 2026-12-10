using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using MyTelegram.Abstractions;
using MyTelegram.Core;
using MyTelegram.EventBus;
using MyTelegram.EventBus.RabbitMQ;
using MyTelegram.Schema;
using MyTelegram.Schema.Extensions;
using MyTelegram.Services.Serializers;
using MyTelegram.Services.Services;
using RabbitMQ.Client;

namespace MyTelegram.Services.Tests;

public sealed class UpdatesTransportAndPartitioningTests
{
    [Fact]
    public void RabbitMqEventBus_ComputeShardIndex_IsDeterministicForKeyAndRoundRobinForNull()
    {
        long rr = 0;
        var shardA1 = RabbitMqEventBus.ComputeShardIndex(2_000_005L, 16, ref rr);
        var shardA2 = RabbitMqEventBus.ComputeShardIndex(2_000_005L, 16, ref rr);
        shardA1.ShouldBe(shardA2);
        shardA1.ShouldBeInRange(0, 15);
        rr.ShouldBe(0);

        // Distribution sanity: 64 consecutive user IDs should hit multiple shards
        var distinctShards = Enumerable.Range(1, 64)
            .Select(id => RabbitMqEventBus.ComputeShardIndex(id, 16, ref rr))
            .Distinct()
            .Count();
        distinctShards.ShouldBeGreaterThan(8);

        // Null partition key advances round-robin counter
        var rrShards = Enumerable.Range(0, 8)
            .Select(_ => RabbitMqEventBus.ComputeShardIndex(null, 4, ref rr))
            .ToArray();
        rrShards.ShouldBe([1, 2, 3, 0, 1, 2, 3, 0]);
    }

    [Fact]
    public void RabbitMqEventBus_TryReadPartitionKeyHeader_ParsesNumericAndEncodedValues()
    {
        var propsLong = new BasicProperties { Headers = new Dictionary<string, object?> { [RabbitMqEventBus.PartitionKeyHeaderName] = 123456789L } };
        RabbitMqEventBus.TryReadPartitionKeyHeader(propsLong).ShouldBe(123456789L);

        var propsInt = new BasicProperties { Headers = new Dictionary<string, object?> { [RabbitMqEventBus.PartitionKeyHeaderName] = 42 } };
        RabbitMqEventBus.TryReadPartitionKeyHeader(propsInt).ShouldBe(42L);

        var propsBytes = new BasicProperties { Headers = new Dictionary<string, object?> { [RabbitMqEventBus.PartitionKeyHeaderName] = Encoding.UTF8.GetBytes("-9876543210") } };
        RabbitMqEventBus.TryReadPartitionKeyHeader(propsBytes).ShouldBe(-9876543210L);

        var propsString = new BasicProperties { Headers = new Dictionary<string, object?> { [RabbitMqEventBus.PartitionKeyHeaderName] = "555" } };
        RabbitMqEventBus.TryReadPartitionKeyHeader(propsString).ShouldBe(555L);

        RabbitMqEventBus.TryReadPartitionKeyHeader(new BasicProperties()).ShouldBeNull();
        RabbitMqEventBus.TryReadPartitionKeyHeader(null).ShouldBeNull();
    }

    [Fact]
    public void RabbitMqEventBus_TransientRoutingKeys_IncludesHotPathMtprotoEvents()
    {
        RabbitMqEventBus.TransientRoutingKeys.ShouldContain("EncryptedMessage");
        RabbitMqEventBus.TransientRoutingKeys.ShouldContain("EncryptedMessageResponse");
        RabbitMqEventBus.TransientRoutingKeys.ShouldContain("DomainEventMessage");
        RabbitMqEventBus.TransientRoutingKeys.ShouldContain("LayeredPushMessageCreatedIntegrationEvent");
        RabbitMqEventBus.TransientRoutingKeys.ShouldContain("LayeredAuthKeyIdMessageCreatedIntegrationEvent");
        RabbitMqEventBus.TransientRoutingKeys.ShouldContain("PushMessageToPeerEvent");
        RabbitMqEventBus.TransientRoutingKeys.ShouldContain("MessengerCommandDataReceivedEvent");
        RabbitMqEventBus.TransientRoutingKeys.ShouldContain("MessengerQueryDataReceivedEvent");
        RabbitMqEventBus.TransientRoutingKeys.ShouldContain("UserIsOnlineEvent");
    }

    [Fact]
    public void MessengerRabbitMqPartitionKeyResolver_ExtractsSessionKeyFromBinaryPayloads()
    {
        var resolver = new MessengerRabbitMqPartitionKeyResolver();

        var cmdEvent = new MessengerCommandDataReceivedEvent(
            ConnectionId: "conn-42",
            ConnectionType: ConnectionType.Generic,
            RequestId: Guid.NewGuid(),
            ObjectId: 0x12345678u,
            UserId: 2_000_010L,
            ReqMsgId: 999999L,
            SeqNumber: 1,
            AuthKeyId: 11111111L,
            PermAuthKeyId: 22222222L,
            Data: new byte[] { 1, 2, 3, 4 },
            Layer: 237,
            Date: 1700000000L,
            DeviceType: DeviceType.Desktop,
            ClientIp: "127.0.0.1",
            SessionId: 777L,
            AccessHashKeyId: 888L);

        var cmdSerializer = new MessengerCommandDataReceivedEventEventDataSerializer();
        using var cmdWriter = new CommunityToolkit.HighPerformance.Buffers.ArrayPoolBufferWriter<byte>();
        cmdSerializer.Serialize(cmdWriter, cmdEvent);
        resolver.ResolvePartitionKey(nameof(MessengerCommandDataReceivedEvent), cmdWriter.WrittenMemory)
            .ShouldBe(22222222L);

        // When PermAuthKeyId is 0, falls back to AuthKeyId
        var cmdNoPerm = cmdEvent with { PermAuthKeyId = 0 };
        using var cmdNoPermWriter = new CommunityToolkit.HighPerformance.Buffers.ArrayPoolBufferWriter<byte>();
        cmdSerializer.Serialize(cmdNoPermWriter, cmdNoPerm);
        resolver.ResolvePartitionKey(nameof(MessengerCommandDataReceivedEvent), cmdNoPermWriter.WrittenMemory)
            .ShouldBe(11111111L);

        // UserIsOnlineEvent
        var onlineEvent = new UserIsOnlineEvent(
            UserId: 2_000_010L,
            TempAuthKeyId: 33333333L,
            PermAuthKeyId: 44444444L);
        var onlineSerializer = new UserIsOnlineEventEventDataSerializer();
        using var onlineWriter = new CommunityToolkit.HighPerformance.Buffers.ArrayPoolBufferWriter<byte>();
        onlineSerializer.Serialize(onlineWriter, onlineEvent);
        resolver.ResolvePartitionKey(nameof(UserIsOnlineEvent), onlineWriter.WrittenMemory)
            .ShouldBe(44444444L);
    }

    [Fact]
    public void RequestTimingHelper_HandlesUnsetSecondsMillisecondsAndClockSkew()
    {
        const long nowMs = 1_750_000_000_500L;

        RequestTimingHelper.GetElapsedMilliseconds(0, nowMs).ShouldBeNull();
        RequestTimingHelper.GetElapsedMilliseconds(-10, nowMs).ShouldBeNull();

        // 10-digit Unix seconds
        RequestTimingHelper.GetElapsedMilliseconds(1_750_000_000L, nowMs).ShouldBe(500L);

        // 13-digit Unix milliseconds
        RequestTimingHelper.GetElapsedMilliseconds(1_750_000_000_250L, nowMs).ShouldBe(250L);

        // Slight clock skew in future clamps to 0
        RequestTimingHelper.GetElapsedMilliseconds(1_750_000_001_000L, nowMs).ShouldBe(0L);
    }

    [Fact]
    public async Task MessageQueueProcessor_PreservesStrictPerKeyFifoOrderUnderConcurrency()
    {
        var recorded = new ConcurrentQueue<int>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const int totalItems = 100;

        var dataProcessor = new Mock<IDataProcessor<int>>();
        dataProcessor
            .Setup(p => p.ProcessAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns<int, CancellationToken>(async (item, _) =>
            {
                if (item % 10 == 0)
                {
                    await Task.Yield();
                }

                recorded.Enqueue(item);
                if (recorded.Count == totalItems)
                {
                    done.TrySetResult();
                }
            });

        using var processor = new MessageQueueProcessor<int>(
            dataProcessor.Object,
            NullLogger<MessageQueueProcessor<int>>.Instance);

        for (var i = 0; i < totalItems; i++)
        {
            processor.Enqueue(i, key: 42L);
        }

        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        recorded.ToArray().ShouldBe(Enumerable.Range(0, totalItems).ToArray());
    }

    [Fact]
    public async Task SessionMessageDataProcessor_SerializesRpcResultOnceAndAppliesGzipAboveThreshold()
    {
        var published = new List<(object EventData, long? PartitionKey)>();
        var eventBus = new Mock<IEventBus>();
        eventBus
            .Setup(e => e.PublishAsync(It.IsAny<DataResultResponseReceivedEvent>(), It.IsAny<long?>(), It.IsAny<string?>()))
            .Callback<DataResultResponseReceivedEvent, long?, string?>((ev, pk, _) => published.Add((ev, pk)))
            .Returns(Task.CompletedTask);

        var gzip = new GZipHelper();
        var processor = new SessionMessageDataProcessor(eventBus.Object, gzip);

        // 1) Small payload (< 500 bytes): serialized directly without TGzipPacked
        var smallRpc = new TRpcResult
        {
            ReqMsgId = 1001L,
            Result = new TBoolTrue()
        };
        var smallEvt = new DataResultResponseReceivedEvent(
            ConnectionId: "conn-1",
            PermAuthKeyId: 5000L,
            TempAuthKeyId: 6000L,
            SessionId: 100L,
            ReqMsgId: 1001L,
            Data: ReadOnlyMemory<byte>.Empty)
        {
            DataObject = smallRpc
        };

        await processor.ProcessAsync(smallEvt);
        published.Count.ShouldBe(1);
        published[0].PartitionKey.ShouldBe(6000L);

        var smallPublished = published[0].EventData.ShouldBeOfType<DataResultResponseReceivedEvent>();
        ReadOnlyMemory<byte> smallMem = smallPublished.Data;
        var decodedSmall = smallMem.Read<TRpcResult>();
        decodedSmall.ReqMsgId.ShouldBe(1001L);
        decodedSmall.Result.ShouldBeOfType<TBoolTrue>();

        // 2) Large payload (>= 500 bytes): inner Result wrapped in TGzipPacked inside TRpcResult
        var largeText = new string('A', 2000);
        var largeRpc = new TRpcResult
        {
            ReqMsgId = 1002L,
            Result = new TRpcError { ErrorCode = 400, ErrorMessage = largeText }
        };
        var largeEvt = new DataResultResponseReceivedEvent(
            ConnectionId: "conn-1",
            PermAuthKeyId: 5000L,
            TempAuthKeyId: 0L,
            SessionId: 100L,
            ReqMsgId: 1002L,
            Data: ReadOnlyMemory<byte>.Empty)
        {
            DataObject = largeRpc
        };

        await processor.ProcessAsync(largeEvt);
        published.Count.ShouldBe(2);
        published[1].PartitionKey.ShouldBe(5000L);

        var largePublished = published[1].EventData.ShouldBeOfType<DataResultResponseReceivedEvent>();
        largePublished.Data.Length.ShouldBeLessThan(1000);
        ReadOnlyMemory<byte> largeMem = largePublished.Data;
        var decodedLarge = largeMem.Read<TRpcResult>();
        decodedLarge.ReqMsgId.ShouldBe(1002L);
        var packed = decodedLarge.Result.ShouldBeOfType<TGzipPacked>();
        var dest = new byte[4096];
        gzip.Decompress(packed.PackedData, dest, out var written);
        ReadOnlyMemory<byte> unzippedMem = dest.AsMemory(0, written);
        var innerObj = unzippedMem.Read<TRpcError>();
        innerObj.ErrorMessage.ShouldBe(largeText);
    }

    [Fact]
    public void HandlerHelper_LazilyInitializesOnFirstTryGetHandlerWithoutStartupRace()
    {
        var sampleHandler = new SamplePingHandler();
        var resolveCalls = 0;
        var sp = new Mock<IServiceProvider>();
        sp.Setup(s => s.GetService(typeof(IEnumerable<IObjectHandler>)))
            .Returns(() =>
            {
                Interlocked.Increment(ref resolveCalls);
                return new IObjectHandler[] { sampleHandler };
            });

        var helper = new HandlerHelper(sp.Object, NullLogger<HandlerHelper>.Instance);
        var pingCtorId = new RequestPing().ConstructorId;

        // Even BEFORE InitAllHandlers() is called (e.g., RabbitMQ delivers an RPC during host startup),
        // TryGetHandler must lazily initialize and resolve the handler instead of rejecting it!
        helper.TryGetHandler(pingCtorId, out var resolved).ShouldBeTrue();
        resolved.ShouldBeSameAs(sampleHandler);
        resolveCalls.ShouldBe(1);

        // Subsequent explicit InitAllHandlers() call must be idempotent
        helper.InitAllHandlers();
        resolveCalls.ShouldBe(1);
        helper.TryGetHandlerName(pingCtorId, out var name).ShouldBeTrue();
        name.ShouldContain(nameof(SamplePingHandler));
    }

    private sealed class SamplePingHandler : RpcResultObjectHandler<RequestPing, IPong>
    {
        protected override Task<IPong> HandleCoreAsync(IRequestInput input, RequestPing obj)
            => Task.FromResult<IPong>(new TPong { MsgId = input.ReqMsgId, PingId = obj.PingId });
    }
}
