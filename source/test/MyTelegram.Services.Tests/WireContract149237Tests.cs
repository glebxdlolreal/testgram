using System.Buffers;
using MyTelegram.Abstractions;
using MyTelegram.Core;
using MyTelegram.Schema;
using MyTelegram.Services.Serializers;

namespace MyTelegram.Services.Tests;

/// <summary>
/// Binary wire-contract tests verifying <c>EventDataSerializers.g.cs</c> byte-for-byte
/// compatibility with <c>session-server:1.49.237.1209</c> and <c>file-server:1.49.237.1209</c>.
/// </summary>
public sealed class WireContract149237Tests
{
    [Fact]
    public void MessengerCommandDataReceivedEvent_RoundTripAndExactWireLayout_IncludesInvokeAfterDcIdTakeoutId()
    {
        var requestId = Guid.NewGuid();
        var payload = new byte[] { 0x62, 0x8f, 0xf4, 0xfe, 0x01, 0x02, 0x03, 0x04 };
        var evt = new MessengerCommandDataReceivedEvent(
            ConnectionId: "conn-cmd-1",
            ConnectionType: ConnectionType.Generic,
            RequestId: requestId,
            ObjectId: 0xfef48f62u,
            UserId: 2010001L,
            ReqMsgId: 7456789012345678900L,
            SeqNumber: 17,
            AuthKeyId: 111222333444L,
            PermAuthKeyId: 555666777888L,
            Data: payload,
            Layer: Layers.LayerLatest,
            Date: 1765000000L,
            DeviceType: DeviceType.Desktop,
            ClientIp: "10.0.0.42",
            SessionId: 9988776655L,
            AccessHashKeyId: 4433221100L,
            InvokeAfterMsgId: 7456789012345678800L,
            DcId: 2,
            TakeoutId: 887766554433L);

        var serializer = new MessengerCommandDataReceivedEventEventDataSerializer();
        var writer = new ArrayBufferWriter<byte>();
        serializer.Serialize(writer, evt);
        var wire = writer.WrittenMemory;

        // Verify exact raw wire order expected by session-server:1.49.237.1209
        var reader = wire;
        reader.ReadString2().ShouldBe("conn-cmd-1");
        ((ConnectionType)reader.ReadByte()).ShouldBe(ConnectionType.Generic);
        reader.ReadGuid().ShouldBe(requestId);
        reader.ReadUInt32().ShouldBe(0xfef48f62u);
        reader.ReadInt64().ShouldBe(2010001L);
        reader.ReadInt64().ShouldBe(7456789012345678900L);
        reader.ReadInt32().ShouldBe(17);
        reader.ReadInt64().ShouldBe(111222333444L);
        reader.ReadInt64().ShouldBe(555666777888L);
        reader.ReadMemory().ToArray().ShouldBe(payload);
        reader.ReadInt32().ShouldBe(237);
        reader.ReadInt64().ShouldBe(1765000000L);
        ((DeviceType)reader.ReadByte()).ShouldBe(DeviceType.Desktop);
        reader.ReadString2().ShouldBe("10.0.0.42");
        reader.ReadInt64().ShouldBe(9988776655L);
        reader.ReadInt64().ShouldBe(4433221100L);
        reader.ReadInt64().ShouldBe(7456789012345678800L); // InvokeAfterMsgId
        reader.ReadInt32().ShouldBe(2);                    // DcId
        reader.ReadInt64().ShouldBe(887766554433L);        // TakeoutId
        reader.Length.ShouldBe(0);

        // Verify full serializer round-trip
        var restored = serializer.Deserialize(wire);
        using var _ = restored.MemoryOwner;
        restored.ConnectionId.ShouldBe(evt.ConnectionId);
        restored.ConnectionType.ShouldBe(evt.ConnectionType);
        restored.RequestId.ShouldBe(evt.RequestId);
        restored.ObjectId.ShouldBe(evt.ObjectId);
        restored.UserId.ShouldBe(evt.UserId);
        restored.ReqMsgId.ShouldBe(evt.ReqMsgId);
        restored.SeqNumber.ShouldBe(evt.SeqNumber);
        restored.AuthKeyId.ShouldBe(evt.AuthKeyId);
        restored.PermAuthKeyId.ShouldBe(evt.PermAuthKeyId);
        restored.Data.ToArray().ShouldBe(payload);
        restored.Layer.ShouldBe(237);
        restored.Date.ShouldBe(evt.Date);
        restored.DeviceType.ShouldBe(evt.DeviceType);
        restored.ClientIp.ShouldBe(evt.ClientIp);
        restored.SessionId.ShouldBe(evt.SessionId);
        restored.AccessHashKeyId.ShouldBe(evt.AccessHashKeyId);
        restored.InvokeAfterMsgId.ShouldBe(evt.InvokeAfterMsgId);
        restored.DcId.ShouldBe(evt.DcId);
        restored.TakeoutId.ShouldBe(evt.TakeoutId);
    }

    [Fact]
    public void AllDataReceivedEventSubclasses_RoundTripInvokeAfterDcIdAndTakeoutId()
    {
        var reqId = Guid.NewGuid();
        var data = new byte[] { 0xde, 0xad, 0xbe, 0xef };

        void Verify<TEvent>(IEventDataSerializer<TEvent> serializer, TEvent evt, long expectedInvokeAfter, int expectedDcId, long? expectedTakeoutId)
            where TEvent : DataReceivedEvent
        {
            var writer = new ArrayBufferWriter<byte>();
            serializer.Serialize(writer, evt);
            var restored = serializer.Deserialize(writer.WrittenMemory);
            using var _ = restored.MemoryOwner;
            restored.InvokeAfterMsgId.ShouldBe(expectedInvokeAfter);
            restored.DcId.ShouldBe(expectedDcId);
            if (expectedTakeoutId.HasValue)
            {
                restored.TakeoutId.ShouldBe(expectedTakeoutId.Value);
            }
            restored.Data.ToArray().ShouldBe(data);
        }

        Verify(new DataReceivedEventEventDataSerializer(),
            new DataReceivedEvent("c", ConnectionType.Generic, reqId, 1u, 2, 3, 4, 5, 6, data, 237, 7, DeviceType.Android, "1.1.1.1", 8, 9, 100, 2, 200),
            100, 2, 200);
        Verify(new MessengerQueryDataReceivedEventEventDataSerializer(),
            new MessengerQueryDataReceivedEvent("c", ConnectionType.Generic, reqId, 1u, 2, 3, 4, 5, 6, data, 237, 7, DeviceType.Ios, "1.1.1.1", 8, 9, 101, 2, 201),
            101, 2, 201);
        Verify(new MessengerDataReceivedEventEventDataSerializer(),
            new MessengerDataReceivedEvent("c", ConnectionType.Generic, reqId, 1u, 2, 3, 4, 5, 6, data, 237, 7, DeviceType.WebK, "1.1.1.1", 8, 9, 102, 2, 202),
            102, 2, 202);
        Verify(new DownloadDataReceivedEventEventDataSerializer(),
            new DownloadDataReceivedEvent("c", ConnectionType.Media, reqId, 1u, 2, 3, 4, 5, 6, data, 237, 7, DeviceType.Desktop, "1.1.1.1", 8, 9, 103, 4, 203),
            103, 4, 203);
        Verify(new UploadDataReceivedEventEventDataSerializer(),
            new UploadDataReceivedEvent("c", ConnectionType.Media, reqId, 1u, 2, 3, 4, 5, 6, data, 237, 7, DeviceType.Desktop, "1.1.1.1", 8, 9, 104, 4, 204),
            104, 4, 204);
        Verify(new StickerDataReceivedEventEventDataSerializer(),
            new StickerDataReceivedEvent("c", ConnectionType.Generic, reqId, 1u, 2, 3, 4, 5, 6, data, 237, 7, DeviceType.MacOs, "1.1.1.1", 8, 9, 105, 2, 205),
            105, 2, 205);
        Verify(new UpdatesDataReceivedEventEventDataSerializer(),
            new UpdatesDataReceivedEvent("c", ConnectionType.Generic, reqId, 1u, 2, 3, 4, 5, 6, data, 237, 7, DeviceType.Desktop, "1.1.1.1", 8, 9, 106, 2, 206),
            106, 2, 206);

        // AcksDataReceivedEvent carries InvokeAfterMsgId + DcId (no TakeoutId on wire)
        var ackEvt = new AcksDataReceivedEvent("c", ConnectionType.Generic, reqId, 1u, 2, 3, 4, 5, 6, data, 237, 7, DeviceType.Desktop, "1.1.1.1", 8, 9, 107, 2);
        Verify(new AcksDataReceivedEventEventDataSerializer(), ackEvt, 107, 2, null);
    }

    [Fact]
    public void DataResultResponseReceivedEvent_RoundTripAndExactWireLayout_IncludesPermAuthKeyIdAfterConnectionId()
    {
        var payload = new byte[] { 0xb5, 0x75, 0x72, 0x99 };
        var evt = new DataResultResponseReceivedEvent(
            ConnectionId: "conn-resp-1",
            PermAuthKeyId: 900100200300L,
            TempAuthKeyId: 100200300400L,
            SessionId: 500600700800L,
            ReqMsgId: 7456789000000000001L,
            Data: payload);

        var serializer = new DataResultResponseReceivedEventEventDataSerializer();
        var writer = new ArrayBufferWriter<byte>();
        serializer.Serialize(writer, evt);
        var wire = writer.WrittenMemory;

        // Exact wire order: ConnectionId, PermAuthKeyId, TempAuthKeyId, SessionId, ReqMsgId, Data
        var reader = wire;
        reader.ReadString2().ShouldBe("conn-resp-1");
        reader.ReadInt64().ShouldBe(900100200300L);
        reader.ReadInt64().ShouldBe(100200300400L);
        reader.ReadInt64().ShouldBe(500600700800L);
        reader.ReadInt64().ShouldBe(7456789000000000001L);
        reader.ReadMemory().ToArray().ShouldBe(payload);
        reader.Length.ShouldBe(0);

        var restored = serializer.Deserialize(wire);
        using var _ = restored.MemoryOwner;
        restored.ConnectionId.ShouldBe("conn-resp-1");
        restored.PermAuthKeyId.ShouldBe(900100200300L);
        restored.TempAuthKeyId.ShouldBe(100200300400L);
        restored.SessionId.ShouldBe(500600700800L);
        restored.ReqMsgId.ShouldBe(7456789000000000001L);
        restored.Data.ToArray().ShouldBe(payload);
    }

    [Fact]
    public void FileDataResultResponseReceivedEvent_RoundTripAndExactWireLayout_IncludesPermAuthKeyIdAfterConnectionId()
    {
        var payload = new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05 };
        var evt = new FileDataResultResponseReceivedEvent(
            ConnectionId: "conn-file-1",
            PermAuthKeyId: 800100200300L,
            TempAuthKeyId: 200300400500L,
            SessionId: 600700800900L,
            ReqMsgId: 7456789000000000002L,
            Data: payload);

        var serializer = new FileDataResultResponseReceivedEventEventDataSerializer();
        var writer = new ArrayBufferWriter<byte>();
        serializer.Serialize(writer, evt);
        var wire = writer.WrittenMemory;

        var reader = wire;
        reader.ReadString2().ShouldBe("conn-file-1");
        reader.ReadInt64().ShouldBe(800100200300L);
        reader.ReadInt64().ShouldBe(200300400500L);
        reader.ReadInt64().ShouldBe(600700800900L);
        reader.ReadInt64().ShouldBe(7456789000000000002L);
        reader.ReadMemory().ToArray().ShouldBe(payload);
        reader.Length.ShouldBe(0);

        var restored = serializer.Deserialize(wire);
        using var _ = restored.MemoryOwner;
        restored.ConnectionId.ShouldBe("conn-file-1");
        restored.PermAuthKeyId.ShouldBe(800100200300L);
        restored.TempAuthKeyId.ShouldBe(200300400500L);
        restored.SessionId.ShouldBe(600700800900L);
        restored.ReqMsgId.ShouldBe(7456789000000000002L);
        restored.Data.ToArray().ShouldBe(payload);
    }

    [Fact]
    public void PushMessageToPeerEvent_RoundTripAndExact7FieldWireLayout_HasNoGlobalSeqNo()
    {
        var payload = new byte[] { 0xaa, 0xbb, 0xcc, 0xdd };
        var evt = new PushMessageToPeerEvent(
            PeerType: (int)PeerType.Channel,
            PeerId: 800000000001L,
            Data: payload,
            ExcludeAuthKeyId: 1111L,
            ExcludeUid: 2222L,
            OnlySendToThisAuthKeyId: 3333L,
            Pts: 456);

        var serializer = new PushMessageToPeerEventEventDataSerializer();
        var writer = new ArrayBufferWriter<byte>();
        serializer.Serialize(writer, evt);
        var wire = writer.WrittenMemory;

        // Exact 7 fields, NO GlobalSeqNo trailing int64!
        var reader = wire;
        reader.ReadInt32().ShouldBe((int)PeerType.Channel);
        reader.ReadInt64().ShouldBe(800000000001L);
        reader.ReadMemory().ToArray().ShouldBe(payload);
        reader.ReadInt64().ShouldBe(1111L);
        reader.ReadInt64().ShouldBe(2222L);
        reader.ReadInt64().ShouldBe(3333L);
        reader.ReadInt32().ShouldBe(456);
        reader.Length.ShouldBe(0);

        var restored = serializer.Deserialize(wire);
        using var _ = restored.MemoryOwner;
        restored.PeerType.ShouldBe((int)PeerType.Channel);
        restored.PeerId.ShouldBe(800000000001L);
        restored.Data.ToArray().ShouldBe(payload);
        restored.ExcludeAuthKeyId.ShouldBe(1111L);
        restored.ExcludeUid.ShouldBe(2222L);
        restored.OnlySendToThisAuthKeyId.ShouldBe(3333L);
        restored.Pts.ShouldBe(456);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1793392616)]
    public void LayeredPushMessageCreatedIntegrationEvent_RoundTripAndExactWireLayout_HasNoGlobalSeqNo(int? reportDeliveryUntilDate)
    {
        var payload = new byte[] { 0x10, 0x20, 0x30 };
        var pushData = new PushData(
            "MESSAGE_TEXT",
            ["Alice", "hi"],
            2010001L,
            new PushNotificationCustomData { FromId = 2010002L, MsgId = 42, ReportDeliveryUntilDate = reportDeliveryUntilDate },
            "default");
        var evt = new LayeredPushMessageCreatedIntegrationEvent(
            PeerType: PeerType.User,
            PeerId: 2010001L,
            Data: payload,
            ExcludeAuthKeyId: 11L,
            ExcludeUserId: 12L,
            OnlySendToUserId: null,
            OnlySendToThisAuthKeyId: null,
            Pts: 789,
            Qts: 3,
            PushData: pushData,
            ExcludeUserIds: [2010002L, 2010003L]);

        var serializer = new LayeredPushMessageCreatedIntegrationEventEventDataSerializer();
        var writer = new ArrayBufferWriter<byte>();
        serializer.Serialize(writer, evt);
        var wire = writer.WrittenMemory;

        // Verify exact session-server:1.49.237.1209 field order (NO GlobalSeqNo between Qts and PushData!)
        var reader = wire;
        ((PeerType)reader.ReadByte()).ShouldBe(PeerType.User);
        reader.ReadInt64().ShouldBe(2010001L);
        reader.ReadMemory().ToArray().ShouldBe(payload);
        reader.ReadNullableInt64().ShouldBe(11L);
        reader.ReadNullableInt64().ShouldBe(12L);
        reader.ReadNullableInt64().ShouldBeNull();
        reader.ReadNullableInt64().ShouldBeNull();
        reader.ReadInt32().ShouldBe(789);
        reader.ReadNullableInt32().ShouldBe(3);
        var rawPushData = reader.ReadPushData();
        rawPushData.ShouldNotBeNull();
        rawPushData!.LocKey.ShouldBe("MESSAGE_TEXT");
        rawPushData.Custom!.MsgId.ShouldBe(42);
        var rawExcludeUserIds = reader.ReadList();
        rawExcludeUserIds.ShouldBe([2010002L, 2010003L]);

        // Full serializer round-trip also restores trailing ReportDeliveryUntilDate
        var restored = serializer.Deserialize(wire);
        using var _ = restored.MemoryOwner;
        restored.PeerType.ShouldBe(PeerType.User);
        restored.PeerId.ShouldBe(2010001L);
        restored.Data.ToArray().ShouldBe(payload);
        restored.ExcludeAuthKeyId.ShouldBe(11L);
        restored.ExcludeUserId.ShouldBe(12L);
        restored.Pts.ShouldBe(789);
        restored.Qts.ShouldBe(3);
        restored.PushData!.Custom!.ReportDeliveryUntilDate.ShouldBe(reportDeliveryUntilDate);
        restored.ExcludeUserIds.ShouldBe([2010002L, 2010003L]);
    }

    [Fact]
    public void LayeredAuthKeyIdMessageCreatedIntegrationEvent_RoundTripAndExact4FieldWireLayout_HasNoGlobalSeqNo()
    {
        var payload = new byte[] { 0xca, 0xfe, 0xba, 0xbe };
        var evt = new LayeredAuthKeyIdMessageCreatedIntegrationEvent(
            AuthKeyId: 777888999000L,
            Data: payload,
            Pts: 321,
            Qts: 99);

        var serializer = new LayeredAuthKeyIdMessageCreatedIntegrationEventEventDataSerializer();
        var writer = new ArrayBufferWriter<byte>();
        serializer.Serialize(writer, evt);
        var wire = writer.WrittenMemory;

        // Exact 4 fields, NO GlobalSeqNo!
        var reader = wire;
        reader.ReadInt64().ShouldBe(777888999000L);
        reader.ReadMemory().ToArray().ShouldBe(payload);
        reader.ReadInt32().ShouldBe(321);
        reader.ReadNullableInt32().ShouldBe(99);
        reader.Length.ShouldBe(0);

        var restored = serializer.Deserialize(wire);
        using var _ = restored.MemoryOwner;
        restored.AuthKeyId.ShouldBe(777888999000L);
        restored.Data.ToArray().ShouldBe(payload);
        restored.Pts.ShouldBe(321);
        restored.Qts.ShouldBe(99);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EncryptedMessage_RoundTripAndExactWireLayout_IncludesQuickAckRequested(bool quickAckRequested)
    {
        var msgKey = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        var encryptedData = new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88 };
        var requestId = Guid.NewGuid();
        var evt = new EncryptedMessage(
            AuthKeyId: 12345678901234L,
            MsgKey: msgKey,
            EncryptedData: encryptedData,
            ConnectionId: "gw-conn-9",
            ConnectionType: ConnectionType.Generic,
            DcId: 2,
            ClientIp: "192.0.2.10",
            RequestId: requestId,
            Date: 1765001234L,
            QuickAckRequested: quickAckRequested);

        var serializer = new EncryptedMessageEventDataSerializer();
        var writer = new ArrayBufferWriter<byte>();
        serializer.Serialize(writer, evt);
        var wire = writer.WrittenMemory;

        var reader = wire;
        reader.ReadInt64().ShouldBe(12345678901234L);
        reader.ReadMemory().ToArray().ShouldBe(msgKey);
        reader.ReadMemory().ToArray().ShouldBe(encryptedData);
        reader.ReadString2().ShouldBe("gw-conn-9");
        ((ConnectionType)reader.ReadByte()).ShouldBe(ConnectionType.Generic);
        reader.ReadInt32().ShouldBe(2);
        reader.ReadString2().ShouldBe("192.0.2.10");
        reader.ReadGuid().ShouldBe(requestId);
        reader.ReadInt64().ShouldBe(1765001234L);
        reader.ReadBoolean().ShouldBe(quickAckRequested);
        reader.Length.ShouldBe(0);

        var restored = serializer.Deserialize(wire);
        using var _ = restored.MemoryOwner;
        restored.AuthKeyId.ShouldBe(evt.AuthKeyId);
        restored.MsgKey.ToArray().ShouldBe(msgKey);
        restored.EncryptedData.ToArray().ShouldBe(encryptedData);
        restored.ConnectionId.ShouldBe(evt.ConnectionId);
        restored.ConnectionType.ShouldBe(evt.ConnectionType);
        restored.DcId.ShouldBe(evt.DcId);
        restored.ClientIp.ShouldBe(evt.ClientIp);
        restored.RequestId.ShouldBe(evt.RequestId);
        restored.Date.ShouldBe(evt.Date);
        restored.QuickAckRequested.ShouldBe(quickAckRequested);
    }

    [Fact]
    public void QuickAckEvent_RoundTripAndExactWireLayout()
    {
        var evt = new QuickAckEvent(
            AuthKeyId: 98765432109876L,
            ConnectionId: "gw-conn-qa",
            QuickAckToken: 0x80aabbccu);

        var serializer = new QuickAckEventEventDataSerializer();
        var writer = new ArrayBufferWriter<byte>();
        serializer.Serialize(writer, evt);
        var wire = writer.WrittenMemory;

        var reader = wire;
        reader.ReadInt64().ShouldBe(98765432109876L);
        reader.ReadString2().ShouldBe("gw-conn-qa");
        reader.ReadUInt32().ShouldBe(0x80aabbccu);
        reader.Length.ShouldBe(0);

        var restored = serializer.Deserialize(wire);
        restored.ShouldBe(evt);
    }

    [Theory]
    [InlineData(104857600L)]
    [InlineData(null)]
    public void TakeoutCacheItem_KeyFormatAnd11FieldBinaryWireLayout(long? fileMaxSize)
    {
        TakeoutCacheItem.GetCacheKey(2010001L).ShouldBe("takeout:2010001");
        TakeoutCacheItem.IdleTimeoutSeconds.ShouldBe(24 * 60 * 60);

        var item = new TakeoutCacheItem(
            Contacts: true,
            MessageUsers: true,
            MessageChats: false,
            MessageMegagroups: true,
            MessageChannels: false,
            Files: true,
            FileMaxSize: fileMaxSize,
            TakeoutId: 5566778899L,
            UserId: 2010001L,
            CreatedAt: 1765000000L,
            LastActiveAt: 1765000600L);

        var serializer = new TakeoutCacheItemEventDataSerializer();
        var writer = new ArrayBufferWriter<byte>();
        serializer.Serialize(writer, item);
        var wire = writer.WrittenMemory;

        // Verify all 11 fields in exact session-server:1.49.237.1209 wire order
        var reader = wire;
        reader.ReadBoolean().ShouldBeTrue();
        reader.ReadBoolean().ShouldBeTrue();
        reader.ReadBoolean().ShouldBeFalse();
        reader.ReadBoolean().ShouldBeTrue();
        reader.ReadBoolean().ShouldBeFalse();
        reader.ReadBoolean().ShouldBeTrue();
        reader.ReadNullableInt64().ShouldBe(fileMaxSize);
        reader.ReadInt64().ShouldBe(5566778899L);
        reader.ReadInt64().ShouldBe(2010001L);
        reader.ReadInt64().ShouldBe(1765000000L);
        reader.ReadInt64().ShouldBe(1765000600L);
        reader.Length.ShouldBe(0);

        var restored = serializer.Deserialize(wire);
        restored.ShouldBe(item);
    }
}
