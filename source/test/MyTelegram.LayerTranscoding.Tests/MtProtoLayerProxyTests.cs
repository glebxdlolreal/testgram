using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using MyTelegram.GatewayServer.Serializers;

namespace MyTelegram.LayerTranscoding.Tests;

public sealed class MtProtoLayerProxyTests
{
    private static (MtProtoLayerProxy Proxy, MtProtoEnvelopeCrypto Crypto, InMemoryAuthKeyStore KeyStore, InMemorySessionLayerStore LayerStore, TlLayerRegistry Registry) CreateSut()
    {
        var registry = new TlLayerRegistry();
        var id32 = new Id32Mapper();
        var rules = new SemanticRuleEngine();
        var transcoder = new LayerTranscoder(registry, id32, rules);
        var aes = new MyTelegram.Core.AesHelper();
        var crypto = new MtProtoEnvelopeCrypto(aes);
        var keyStore = new InMemoryAuthKeyStore();
        var layerStore = new InMemorySessionLayerStore(registry.CanonicalLayer);
        var proxy = new MtProtoLayerProxy(crypto, transcoder, keyStore, layerStore, NullLogger<MtProtoLayerProxy>.Instance);
        return (proxy, crypto, keyStore, layerStore, registry);
    }

    [Fact]
    public void PushHeartbeat_requires_the_dedicated_delay_and_a_complete_frame()
    {
        var ping = Convert.FromHexString("8c7b42f30100000000000000a4010000");
        Assert.True(MtProtoLayerProxy.IsPushHeartbeat(ping));
        var container = Convert.FromHexString("dcf8f1730100000001000000000000000000000010000000").Concat(ping).ToArray();
        Assert.True(MtProtoLayerProxy.IsPushHeartbeat(container));
        Assert.False(MtProtoLayerProxy.IsPushHeartbeat(container.AsSpan(0, container.Length - 1)));
        BinaryPrimitives.WriteInt32LittleEndian(ping.AsSpan(12), 35);
        Assert.False(MtProtoLayerProxy.IsPushHeartbeat(ping));
    }

    private static (long AuthKeyId, byte[] AuthKey) CreateRandomAuthKey()
    {
        var key = new byte[256];
        RandomNumberGenerator.Fill(key);
        var helper = new AuthKeyIdHelper();
        return (helper.GetAuthKeyId(key), key);
    }

    [Fact]
    public async Task MsgContainer_WithInvokeWithLayer224_AndSecondRpc_TranscodesBothInOrder()
    {
        var (proxy, crypto, keyStore, _, registry) = CreateSut();
        var (authKeyId, authKey) = CreateRandomAuthKey();
        await keyStore.SetAuthKeyAsync(authKeyId, authKey, isPermanent: true);

        var l224 = registry.GetSchema(224);
        var getCfg = new TlObject(l224.FunctionsByName["help.getConfig"], new Dictionary<string, TlValue>());
        var init = new TlObject(l224.FunctionsByName["initConnection"], new Dictionary<string, TlValue>
        {
            ["api_id"] = new TlInt(2040),
            ["device_model"] = new TlString("Desktop"),
            ["system_version"] = new TlString("Linux"),
            ["app_version"] = new TlString("5.0"),
            ["system_lang_code"] = new TlString("en"),
            ["lang_pack"] = new TlString("tdesktop"),
            ["lang_code"] = new TlString("en"),
            ["query"] = getCfg,
        }, genericQuery: getCfg);
        var inv = new TlObject(l224.FunctionsByName["invokeWithLayer"], new Dictionary<string, TlValue>
        {
            ["layer"] = new TlInt(224),
            ["query"] = init,
        }, genericQuery: init);

        // Second RPC in the SAME container uses Layer 224 contacts.search#11f812d8 (changed ctor ID vs L237 #05f58d0f!)
        var searchDef224 = l224.FunctionsByName["contacts.search"];
        var searchObj = new TlObject(searchDef224, new Dictionary<string, TlValue>
        {
            ["q"] = new TlString("alice"),
            ["limit"] = new TlInt(10),
        });

        var invBytes = Serialize(inv);
        var searchBytes = Serialize(searchObj);

        // Build msg_container with entry 0 = invokeWithLayer(224, help.getConfig), entry 1 = contacts.search (L224)
        var cw = new TlBinaryWriter();
        cw.WriteUInt32(MtProtoServiceMessages.MsgContainer);
        cw.WriteInt32(2);
        cw.WriteInt64(1001L); cw.WriteInt32(1); cw.WriteInt32(invBytes.Length); cw.WriteRawBytes(invBytes);
        cw.WriteInt64(1005L); cw.WriteInt32(3); cw.WriteInt32(searchBytes.Length); cw.WriteRawBytes(searchBytes);

        var clientEnv = new MtProtoEnvelope(Salt: 77L, SessionId: 8888L, MessageId: 2000L, SeqNo: 0, MessageData: cw.ToArray(), IsMtProto1: false);
        var (msgKey, enc) = crypto.EncryptV2Parts(authKey, clientEnv, MtProtoDirection.ClientToServer);
        var incoming = new EncryptedMessage(authKeyId, msgKey, enc, "conn1", ConnectionType.Generic, 1, "127.0.0.1", Guid.NewGuid(), 1700000000);

        var toServer = await proxy.TransformClientToServerAsync(incoming);
        crypto.TryDecrypt(authKey, toServer.MsgKey.Span, toServer.EncryptedData.Span, MtProtoDirection.ClientToServer, out var serverEnv).ShouldBeTrue();
        serverEnv.SessionId.ShouldBe(8888L);
        serverEnv.MessageId.ShouldBe(2000L);

        // Verify both container entries are now canonical Layer 237!
        var cr = new TlBinaryReader(serverEnv.MessageData);
        cr.ReadUInt32().ShouldBe(MtProtoServiceMessages.MsgContainer);
        cr.ReadInt32().ShouldBe(2);

        cr.ReadInt64().ShouldBe(1001L);
        cr.ReadInt32().ShouldBe(1);
        var b0 = cr.ReadFixedBytes(cr.ReadInt32());
        var r0 = new TlBinaryReader(b0);
        var o0 = r0.ReadBoxedObject(registry.CanonicalServerSchema).ShouldBeOfType<TlObject>();
        ((TlInt)o0.Fields["layer"]).Value.ShouldBe(237);

        cr.ReadInt64().ShouldBe(1005L);
        cr.ReadInt32().ShouldBe(3);
        var b1 = cr.ReadFixedBytes(cr.ReadInt32());
        var r1 = new TlBinaryReader(b1);
        var o1 = r1.ReadBoxedObject(registry.CanonicalServerSchema).ShouldBeOfType<TlObject>();
        o1.Definition.Name.ShouldBe("contacts.search");
        o1.Definition.ConstructorId.ShouldBe(registry.CanonicalServerSchema.FunctionsByName["contacts.search"].ConstructorId);
        ((TlString)o1.Fields["q"]).Value.ShouldBe("alice");
    }

    [Fact]
    public async Task Layer237_ZeroRewritePassthrough_ForInboundAndOutbound()
    {
        var (proxy, crypto, keyStore, layerStore, registry) = CreateSut();
        var (authKeyId, authKey) = CreateRandomAuthKey();
        await keyStore.SetAuthKeyAsync(authKeyId, authKey, isPermanent: true);

        var l237 = registry.GetSchema(237);
        var getCfg = new TlObject(l237.FunctionsByName["help.getConfig"], new Dictionary<string, TlValue>());
        var init = new TlObject(l237.FunctionsByName["initConnection"], new Dictionary<string, TlValue>
        {
            ["api_id"] = new TlInt(2040),
            ["device_model"] = new TlString("Desktop"),
            ["system_version"] = new TlString("Linux"),
            ["app_version"] = new TlString("5.0"),
            ["system_lang_code"] = new TlString("en"),
            ["lang_pack"] = new TlString("tdesktop"),
            ["lang_code"] = new TlString("en"),
            ["query"] = getCfg,
        }, genericQuery: getCfg);
        var inv = new TlObject(l237.FunctionsByName["invokeWithLayer"], new Dictionary<string, TlValue>
        {
            ["layer"] = new TlInt(237),
            ["query"] = init,
        }, genericQuery: init);

        // 1. Inbound invokeWithLayer(237, initConnection(help.getConfig)): exact same ciphertext untouched!
        var env1 = new MtProtoEnvelope(11L, 999L, 3001L, 1, Serialize(inv), false);
        var (mk1, enc1) = crypto.EncryptV2Parts(authKey, env1, MtProtoDirection.ClientToServer);
        var msg1 = new EncryptedMessage(authKeyId, mk1, enc1, "c237", ConnectionType.Generic, 1, "127.0.0.1", Guid.NewGuid(), 1);
        var out1 = await proxy.TransformClientToServerAsync(msg1);
        ReferenceEquals(out1, msg1).ShouldBeTrue();
        (await layerStore.GetLayerAsync(authKeyId, 999L)).ShouldBe(237);
        (await layerStore.MayRequireEgressTranscodingAsync(authKeyId)).ShouldBeFalse();

        // 2. Subsequent native L237 RPC (account.uploadWallPaper#e39a8f03): also zero-rewrite passthrough!
        var uploadWpDef = l237.FunctionsByName["account.uploadWallPaper"];
        uploadWpDef.ConstructorId.ShouldBe(0xe39a8f03u);
        var uploadWpReq = new TlObject(uploadWpDef, new Dictionary<string, TlValue>
        {
            ["file"] = new TlObject(l237.TypesByName["inputFile"], new Dictionary<string, TlValue>
            {
                ["id"] = new TlLong(1),
                ["parts"] = new TlInt(1),
                ["name"] = new TlString("wp.jpg"),
                ["md5_checksum"] = new TlString(string.Empty),
            }),
            ["mime_type"] = new TlString("image/jpeg"),
            ["settings"] = new TlObject(l237.TypesByName["wallPaperSettings"], new Dictionary<string, TlValue>()),
        });
        var env2 = new MtProtoEnvelope(11L, 999L, 3005L, 3, Serialize(uploadWpReq), false);
        var (mk2, enc2) = crypto.EncryptV2Parts(authKey, env2, MtProtoDirection.ClientToServer);
        var msg2 = new EncryptedMessage(authKeyId, mk2, enc2, "c237", ConnectionType.Generic, 1, "127.0.0.1", Guid.NewGuid(), 1);
        var out2 = await proxy.TransformClientToServerAsync(msg2);
        ReferenceEquals(out2, msg2).ShouldBeTrue();

        // 3. Outbound rpc_result: zero-copy reference-equal passthrough!
        var rpcRes = new TlBinaryWriter();
        rpcRes.WriteUInt32(MtProtoServiceMessages.RpcResult);
        rpcRes.WriteInt64(3001L);
        rpcRes.WriteUInt32(TlSchemaParser.BoolTrueConstructorId);
        var srvPkt = crypto.EncryptPacket(authKeyId, authKey, new MtProtoEnvelope(11L, 999L, 3002L, 1, rpcRes.ToArray(), false), MtProtoDirection.ServerToClient);
        var respIn = new EncryptedMessageResponse(authKeyId, srvPkt, "c237", 1);
        var respOut = await proxy.TransformServerToClientAsync(respIn);
        ReferenceEquals(respOut, respIn).ShouldBeTrue();

        // 4. Historical CID sent on an L237 session (Android DrKLO updates.getDifference#25939651) falls through
        //    and gets normalized to L237 #19c2f763 without enabling egress transcoding!
        var legacyGetDiff = new TlBinaryWriter();
        legacyGetDiff.WriteUInt32(0x25939651u);
        legacyGetDiff.WriteUInt32(0u);
        legacyGetDiff.WriteInt32(10);
        legacyGetDiff.WriteInt32(1_700_000_000);
        legacyGetDiff.WriteInt32(0);
        var env3 = new MtProtoEnvelope(11L, 999L, 3009L, 5, legacyGetDiff.ToArray(), false);
        var (mk3, enc3) = crypto.EncryptV2Parts(authKey, env3, MtProtoDirection.ClientToServer);
        var msg3 = new EncryptedMessage(authKeyId, mk3, enc3, "c237", ConnectionType.Generic, 1, "127.0.0.1", Guid.NewGuid(), 1);
        var out3 = await proxy.TransformClientToServerAsync(msg3);
        ReferenceEquals(out3, msg3).ShouldBeFalse();
        crypto.TryDecrypt(authKey, out3.MsgKey.Span, out3.EncryptedData.Span, MtProtoDirection.ClientToServer, out var srvEnv3).ShouldBeTrue();
        BinaryPrimitives.ReadUInt32LittleEndian(srvEnv3.MessageData).ShouldBe(0x19c2f763u);
        (await layerStore.MayRequireEgressTranscodingAsync(authKeyId)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(99999)]
    public async Task InvalidLayer_UsesCarrierAndReturnsConnectionLayerInvalidWithoutDesyncingSeqNo(int badLayer)
    {
        var (proxy, crypto, keyStore, _, registry) = CreateSut();
        var (authKeyId, authKey) = CreateRandomAuthKey();
        await keyStore.SetAuthKeyAsync(authKeyId, authKey, isPermanent: true);

        var l237 = registry.GetSchema(237);
        var getCfg = new TlObject(l237.FunctionsByName["help.getConfig"], new Dictionary<string, TlValue>());
        var inv = new TlObject(l237.FunctionsByName["invokeWithLayer"], new Dictionary<string, TlValue>
        {
            ["layer"] = new TlInt(badLayer),
            ["query"] = getCfg,
        }, genericQuery: getCfg);

        var env = new MtProtoEnvelope(11L, 22L, 5001L, 1, Serialize(inv), false);
        var (mk, enc) = crypto.EncryptV2Parts(authKey, env, MtProtoDirection.ClientToServer);
        var transformed = await proxy.TransformClientToServerAsync(
            new EncryptedMessage(authKeyId, mk, enc, "c1", ConnectionType.Generic, 1, "127.0.0.1", Guid.NewGuid(), 1));

        // Server receives safe help.getConfig carrier with exact same msg_id=5001, seq_no=1
        crypto.TryDecrypt(authKey, transformed.MsgKey.Span, transformed.EncryptedData.Span, MtProtoDirection.ClientToServer, out var srvEnv).ShouldBeTrue();
        srvEnv.MessageId.ShouldBe(5001L);
        srvEnv.SeqNo.ShouldBe(1);
        srvEnv.MessageData.ShouldBe(MtProtoServiceMessages.HelpGetConfigCarrierBytes);

        // Server answers rpc_result(5001, boolTrue) with server msg_id=5002, seq_no=1
        var rpcRes = new TlBinaryWriter();
        rpcRes.WriteUInt32(MtProtoServiceMessages.RpcResult);
        rpcRes.WriteInt64(5001L);
        rpcRes.WriteUInt32(TlSchemaParser.BoolTrueConstructorId);
        var srvRespEnv = new MtProtoEnvelope(11L, 22L, 5002L, 1, rpcRes.ToArray(), false);
        var srvRespPacket = crypto.EncryptPacket(authKeyId, authKey, srvRespEnv, MtProtoDirection.ServerToClient);

        var clientResp = await proxy.TransformServerToClientAsync(new EncryptedMessageResponse(authKeyId, srvRespPacket, "c1", 1));
        crypto.TryDecrypt(authKey, clientResp.Data.Span.Slice(8, 16), clientResp.Data.Span[24..], MtProtoDirection.ServerToClient, out var outEnv).ShouldBeTrue();
        outEnv.MessageId.ShouldBe(5002L);
        outEnv.SeqNo.ShouldBe(1);

        var r = new TlBinaryReader(outEnv.MessageData);
        r.ReadUInt32().ShouldBe(MtProtoServiceMessages.RpcResult);
        r.ReadInt64().ShouldBe(5001L);
        r.ReadUInt32().ShouldBe(MtProtoServiceMessages.RpcError);
        r.ReadInt32().ShouldBe(400);
        r.ReadString().ShouldBe("CONNECTION_LAYER_INVALID");
    }

    [Fact]
    public async Task UnsupportedLegacyOrUnbundledMethod_ReturnsHonest400MethodInvalid()
    {
        var (proxy, crypto, keyStore, layerStore, registry) = CreateSut();
        var (authKeyId, authKey) = CreateRandomAuthKey();
        await keyStore.SetAuthKeyAsync(authKeyId, authKey, isPermanent: true);
        await layerStore.SetLayerAsync(authKeyId, 33L, 71);

        var l71 = registry.GetSchema(71);
        var obsoleteDef = l71.FunctionsByName["contacts.exportCard"];
        var req = new TlObject(obsoleteDef, new Dictionary<string, TlValue>());

        var env = new MtProtoEnvelope(1L, 33L, 7001L, 3, Serialize(req), false);
        var (mk, enc) = crypto.EncryptV2Parts(authKey, env, MtProtoDirection.ClientToServer);
        var toServer = await proxy.TransformClientToServerAsync(
            new EncryptedMessage(authKeyId, mk, enc, "c1", ConnectionType.Generic, 1, "127.0.0.1", Guid.NewGuid(), 1));

        crypto.TryDecrypt(authKey, toServer.MsgKey.Span, toServer.EncryptedData.Span, MtProtoDirection.ClientToServer, out var srvEnv).ShouldBeTrue();
        srvEnv.MessageData.ShouldBe(MtProtoServiceMessages.HelpGetConfigCarrierBytes);

        var rpcRes = new TlBinaryWriter();
        rpcRes.WriteUInt32(MtProtoServiceMessages.RpcResult);
        rpcRes.WriteInt64(7001L);
        rpcRes.WriteUInt32(TlSchemaParser.BoolTrueConstructorId);
        var srvPacket = crypto.EncryptPacket(authKeyId, authKey, new MtProtoEnvelope(1L, 33L, 7002L, 3, rpcRes.ToArray(), false), MtProtoDirection.ServerToClient);

        var toClient = await proxy.TransformServerToClientAsync(new EncryptedMessageResponse(authKeyId, srvPacket, "c1", 3));
        crypto.TryDecrypt(authKey, toClient.Data.Span.Slice(8, 16), toClient.Data.Span[24..], MtProtoDirection.ServerToClient, out var outEnv).ShouldBeTrue();
        var r = new TlBinaryReader(outEnv.MessageData);
        r.ReadUInt32().ShouldBe(MtProtoServiceMessages.RpcResult);
        r.ReadInt64().ShouldBe(7001L);
        r.ReadUInt32().ShouldBe(MtProtoServiceMessages.RpcError);
        r.ReadInt32().ShouldBe(400);
        r.ReadString().ShouldBe("METHOD_INVALID");
    }

    [Fact]
    public async Task MultiSessionPushFanout_DeliversLayer132_Layer224_AndLayer237FastPathSimultaneously()
    {
        var (proxy, crypto, keyStore, layerStore, registry) = CreateSut();
        var (ak132, key132) = CreateRandomAuthKey();
        var (ak224, key224) = CreateRandomAuthKey();
        var (ak237, key237) = CreateRandomAuthKey();
        await keyStore.SetAuthKeyAsync(ak132, key132, true);
        await keyStore.SetAuthKeyAsync(ak224, key224, true);
        await keyStore.SetAuthKeyAsync(ak237, key237, true);
        await layerStore.SetLayerAsync(ak132, 100L, 132);
        await layerStore.SetLayerAsync(ak224, 200L, 224);
        await layerStore.SetLayerAsync(ak237, 300L, 237);

        var push = new TUpdates
        {
            Date = 1_700_000_500,
            Seq = 5,
            Chats = [],
            Users = [],
            Updates =
            [
                new TUpdateNewMessage
                {
                    Pts = 21,
                    PtsCount = 1,
                    Message = new TMessage
                    {
                        Id = 55,
                        PeerId = new TPeerChannel { ChannelId = 800_000_000_009 },
                        Date = 1_700_000_500,
                        Message = "Broadcast to all layers!",
                    }
                }
            ]
        };
        var canonicalPushBytes = push.ToBytes();

        // Layer 237: zero-copy pass-through (reference equal!)
        var pkt237 = crypto.EncryptPacket(ak237, key237, new MtProtoEnvelope(1L, 300L, 9003L, 1, canonicalPushBytes, false), MtProtoDirection.ServerToClient);
        var resp237In = new EncryptedMessageResponse(ak237, pkt237, "c237", 1);
        var resp237Out = await proxy.TransformServerToClientAsync(resp237In);
        ReferenceEquals(resp237Out, resp237In).ShouldBeTrue();

        // Layer 132: transcoded to 32-bit PeerChannel ID
        var pkt132 = crypto.EncryptPacket(ak132, key132, new MtProtoEnvelope(1L, 100L, 9002L, 1, canonicalPushBytes, false), MtProtoDirection.ServerToClient);
        var resp132Out = await proxy.TransformServerToClientAsync(new EncryptedMessageResponse(ak132, pkt132, "c132", 1));
        crypto.TryDecrypt(key132, resp132Out.Data.Span.Slice(8, 16), resp132Out.Data.Span[24..], MtProtoDirection.ServerToClient, out var env132).ShouldBeTrue();
        var r132 = new TlBinaryReader(env132.MessageData);
        var u132 = r132.ReadBoxedObject(registry.GetSchema(132)).ShouldBeOfType<TlObject>();
        u132.Definition.Name.ShouldBe("updates");
        r132.Remaining.ShouldBe(0);

        // Layer 224: transcoded to Layer 224 message#3ae56482
        var pkt224 = crypto.EncryptPacket(ak224, key224, new MtProtoEnvelope(1L, 200L, 9001L, 1, canonicalPushBytes, false), MtProtoDirection.ServerToClient);
        var resp224Out = await proxy.TransformServerToClientAsync(new EncryptedMessageResponse(ak224, pkt224, "c224", 1));
        crypto.TryDecrypt(key224, resp224Out.Data.Span.Slice(8, 16), resp224Out.Data.Span[24..], MtProtoDirection.ServerToClient, out var env224).ShouldBeTrue();
        var r224 = new TlBinaryReader(env224.MessageData);
        var u224 = r224.ReadBoxedObject(registry.GetSchema(224)).ShouldBeOfType<TlObject>();
        var upd0 = u224.Fields["updates"].ShouldBeOfType<TlVector>().Items[0].ShouldBeOfType<TlObject>();
        upd0.Fields["message"].ShouldBeOfType<TlObject>().Definition.ConstructorId.ShouldBe(0x3ae56482u);
        r224.Remaining.ShouldBe(0);
    }

    [Fact]
    public void AuthKeyCreatedIntegrationEventSerializer_RoundTripsExactWireLayout()
    {
        var key = new byte[256];
        RandomNumberGenerator.Fill(key);
        var answer = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var evt = new AuthKeyCreatedIntegrationEvent("conn-42", ConnectionType.Generic, 9999L, key, 12345L, true, answer, 1);

        var ser = new AuthKeyCreatedIntegrationEventEventDataSerializer();
        var bw = new ArrayBufferWriter<byte>();
        ser.Serialize(bw, evt);

        var restored = ser.Deserialize(bw.WrittenMemory);
        try
        {
            restored.ConnectionId.ShouldBe("conn-42");
            restored.ConnectionType.ShouldBe(ConnectionType.Generic);
            restored.ReqMsgId.ShouldBe(9999L);
            restored.Data.ToArray().ShouldBe(key);
            restored.ServerSalt.ShouldBe(12345L);
            restored.IsPermanent.ShouldBeTrue();
            restored.SetClientDhParamsAnswer.ToArray().ShouldBe(answer);
            restored.DcId.ShouldBe(1);
        }
        finally
        {
            restored.MemoryOwner?.Dispose();
        }
    }

    [Fact]
    public async Task AuthoritativeMissingAuthKey_FlagsAuthKeyNotFound_WhileNonAuthoritativePassesThrough()
    {
        var registry = new TlLayerRegistry();
        var crypto = new MtProtoEnvelopeCrypto(new MyTelegram.Core.AesHelper());
        var transcoder = new LayerTranscoder(registry, new Id32Mapper(), new SemanticRuleEngine());

        var authKey = new byte[256];
        RandomNumberGenerator.Fill(authKey);
        const long authKeyId = -5495783815871666530L; // stale temp PFS key
        var env = new MtProtoEnvelope(1L, 2L, 100L, 1, [0x6b, 0x18, 0xf9, 0xc4], IsMtProto1: false);
        var (msgKey, enc) = crypto.EncryptV2Parts(authKey, env, MtProtoDirection.ClientToServer);
        var packet = new EncryptedMessage(authKeyId, msgKey, enc, "conn-stale", ConnectionType.Generic, 0, "127.0.0.1", Guid.NewGuid(), 0);

        // Authoritative miss -> must signal AuthKeyNotFound (-404) so PFS client renegotiates fresh temp key
        var authMissProxy = new MtProtoLayerProxy(
            crypto, transcoder, new StubMissAuthKeyStore(authoritative: true), new InMemorySessionLayerStore(), NullLogger<MtProtoLayerProxy>.Instance);
        var authRes = await authMissProxy.TransformClientToServerWithStatusAsync(packet);
        authRes.AuthKeyNotFound.ShouldBeTrue();

        // Non-authoritative miss (e.g. transient DB outage) -> must NOT kick client with -404
        var transientProxy = new MtProtoLayerProxy(
            crypto, transcoder, new StubMissAuthKeyStore(authoritative: false), new InMemorySessionLayerStore(), NullLogger<MtProtoLayerProxy>.Instance);
        var transRes = await transientProxy.TransformClientToServerWithStatusAsync(packet);
        transRes.AuthKeyNotFound.ShouldBeFalse();
    }

    [Fact]
    public async Task LayerUpgradeOnSameAuthKey_UpdatesReusedSiblingPushSessionLayer()
    {
        var store = new InMemorySessionLayerStore(canonicalLayer: 237);
        const long authKeyId = 0x12345678L;
        const long mainSid1 = 0x1111L;
        const long pushSid = 0x2222L;
        const long mainSid2 = 0x3333L;

        // Client originally ran Layer 224 on main + push sessions
        await store.SetLayerAsync(authKeyId, mainSid1, 224);
        await store.SetLayerAsync(authKeyId, pushSid, 224);
        (await store.GetLayerAsync(authKeyId, pushSid)).ShouldBe(224);
        (await store.MayRequireEgressTranscodingAsync(authKeyId)).ShouldBeTrue();

        // Client upgrades in-place to Layer 237 on a new main session while reusing pushSid
        await store.SetLayerAsync(authKeyId, mainSid2, 237);
        (await store.GetLayerAsync(authKeyId, pushSid)).ShouldBe(237);
        (await store.GetLayerAsync(authKeyId, mainSid2)).ShouldBe(237);
    }

    [Fact]
    public async Task NonCanonicalLayer_UploadFileAndSaveFilePart_ZeroCopyPassthroughWithoutReEncryptOrGzip()
    {
        var (proxy, crypto, keyStore, layerStore, _) = CreateSut();
        var (authKeyId, authKey) = CreateRandomAuthKey();
        await keyStore.SetAuthKeyAsync(authKeyId, authKey, isPermanent: true);
        await layerStore.SetLayerAsync(authKeyId, 500L, 224);

        // 1. Inbound upload.saveBigFilePart#de7b673d (64KB payload) on Layer 224 -> zero-copy passthrough
        var payloadBytes = new byte[64 * 1024];
        RandomNumberGenerator.Fill(payloadBytes);
        var saveBig = new TlBinaryWriter(64 * 1024 + 32);
        saveBig.WriteUInt32(0xde7b673du);
        saveBig.WriteInt64(99887766L);
        saveBig.WriteInt32(0);
        saveBig.WriteInt32(2);
        saveBig.WriteBytes(payloadBytes);
        var envIn = new MtProtoEnvelope(1L, 500L, 12001L, 1, saveBig.ToArray(), false);
        var (mkIn, encIn) = crypto.EncryptV2Parts(authKey, envIn, MtProtoDirection.ClientToServer);
        var msgIn = new EncryptedMessage(authKeyId, mkIn, encIn, "c-media", ConnectionType.Generic, 1, "127.0.0.1", Guid.NewGuid(), 1);
        var outIn = await proxy.TransformClientToServerAsync(msgIn);
        ReferenceEquals(outIn, msgIn).ShouldBeTrue();

        // 2. Inbound upload.saveFilePart#b304a621 -> zero-copy passthrough
        var saveSmall = new TlBinaryWriter(16 * 1024 + 32);
        saveSmall.WriteUInt32(0xb304a621u);
        saveSmall.WriteInt64(99887767L);
        saveSmall.WriteInt32(0);
        saveSmall.WriteBytes(payloadBytes.AsSpan(0, 16 * 1024));
        var envIn2 = new MtProtoEnvelope(1L, 500L, 12003L, 3, saveSmall.ToArray(), false);
        var (mkIn2, encIn2) = crypto.EncryptV2Parts(authKey, envIn2, MtProtoDirection.ClientToServer);
        var msgIn2 = new EncryptedMessage(authKeyId, mkIn2, encIn2, "c-media", ConnectionType.Generic, 1, "127.0.0.1", Guid.NewGuid(), 1);
        var outIn2 = await proxy.TransformClientToServerAsync(msgIn2);
        ReferenceEquals(outIn2, msgIn2).ShouldBeTrue();

        // 3. Outbound upload.file#096a18d5 (512KB media chunk) on Layer 224 -> zero-copy passthrough (no TL parse, no gzip, no re-encrypt)
        var mediaChunk = new byte[512 * 1024];
        RandomNumberGenerator.Fill(mediaChunk);
        var rpcRes = new TlBinaryWriter(512 * 1024 + 32);
        rpcRes.WriteUInt32(MtProtoServiceMessages.RpcResult);
        rpcRes.WriteInt64(12005L);
        rpcRes.WriteUInt32(0x096a18d5u); // upload.file
        rpcRes.WriteUInt32(0x528a0677u); // storage.fileMp3
        rpcRes.WriteInt32(1_700_000_000);
        rpcRes.WriteBytes(mediaChunk);
        var srvPkt = crypto.EncryptPacket(authKeyId, authKey, new MtProtoEnvelope(1L, 500L, 12006L, 1, rpcRes.ToArray(), false), MtProtoDirection.ServerToClient);
        var respIn = new EncryptedMessageResponse(authKeyId, srvPkt, "c-media", 1);
        var respOut = await proxy.TransformServerToClientAsync(respIn);
        ReferenceEquals(respOut, respIn).ShouldBeTrue();
    }

    [Fact]
    public async Task NonCanonicalLayer_IdenticalWireGetFileRequest_SkipsReEncryption()
    {
        var (proxy, crypto, keyStore, layerStore, registry) = CreateSut();
        var (authKeyId, authKey) = CreateRandomAuthKey();
        await keyStore.SetAuthKeyAsync(authKeyId, authKey, isPermanent: true);
        await layerStore.SetLayerAsync(authKeyId, 501L, 224);

        var l224 = registry.GetSchema(224);
        var loc = new TlObject(l224.TypesByName["inputDocumentFileLocation"], new Dictionary<string, TlValue>
        {
            ["id"] = new TlLong(42L),
            ["access_hash"] = new TlLong(123456L),
            ["file_reference"] = new TlBytes([1, 2, 3, 4]),
            ["thumb_size"] = new TlString(string.Empty),
        });
        var req = new TlObject(l224.FunctionsByName["upload.getFile"], new Dictionary<string, TlValue>
        {
            ["flags"] = new TlInt(0),
            ["location"] = loc,
            ["offset"] = new TlLong(0L),
            ["limit"] = new TlInt(512 * 1024),
        });
        var env = new MtProtoEnvelope(1L, 501L, 13001L, 1, Serialize(req), false);
        var (mk, enc) = crypto.EncryptV2Parts(authKey, env, MtProtoDirection.ClientToServer);
        var msg = new EncryptedMessage(authKeyId, mk, enc, "c-gf", ConnectionType.Generic, 1, "127.0.0.1", Guid.NewGuid(), 1);

        var transformed = await proxy.TransformClientToServerAsync(msg);
        ReferenceEquals(transformed, msg).ShouldBeTrue();
    }

    [Theory]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(48)]
    [InlineData(65536)]
    [InlineData(524288)]
    public void Aes256Ige_MatchesReferenceOpenSslEcbIgeBitForBit(int length)
    {
        var aesHelper = new MyTelegram.Core.AesHelper();
        var key = new byte[32];
        var iv = new byte[32];
        var plain = new byte[length];
        RandomNumberGenerator.Fill(key);
        RandomNumberGenerator.Fill(iv);
        RandomNumberGenerator.Fill(plain);

        var actualCipher = new byte[length];
        var expectedCipher = ReferenceAesIge(plain, key, iv, encrypt: true);
        aesHelper.EncryptIge(plain, key, iv, actualCipher);
        actualCipher.ShouldBe(expectedCipher);

        var actualPlain = new byte[length];
        var expectedPlain = ReferenceAesIge(actualCipher, key, iv, encrypt: false);
        aesHelper.DecryptIge(actualCipher, key, iv, actualPlain);
        actualPlain.ShouldBe(expectedPlain);
        actualPlain.ShouldBe(plain);

        // In-place encrypt + decrypt
        var inPlace = (byte[])plain.Clone();
        aesHelper.EncryptIge(inPlace, key, iv, inPlace);
        inPlace.ShouldBe(expectedCipher);
        aesHelper.DecryptIge(inPlace, key, iv, inPlace);
        inPlace.ShouldBe(plain);
    }

    [Fact]
    public void Aes128Ige_ManagedFallback_RoundTripsAndMatchesReference()
    {
        var aesHelper = new MyTelegram.Core.AesHelper();
        var key = new byte[16];
        var iv = new byte[32];
        var plain = new byte[64];
        RandomNumberGenerator.Fill(key);
        RandomNumberGenerator.Fill(iv);
        RandomNumberGenerator.Fill(plain);

        var cipher = new byte[64];
        aesHelper.EncryptIge(plain, key, iv, cipher);
        cipher.ShouldBe(ReferenceAesIge(plain, key, iv, encrypt: true));

        var recovered = new byte[64];
        aesHelper.DecryptIge(cipher, key, iv, recovered);
        recovered.ShouldBe(plain);
    }

    private static byte[] ReferenceAesIge(byte[] input, byte[] key, byte[] iv, bool encrypt)
    {
        using var aes = System.Security.Cryptography.Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var cryptor = encrypt ? aes.CreateEncryptor(key, null) : aes.CreateDecryptor(key, null);

        var output = new byte[input.Length];
        var prev0 = new byte[16];
        var prev1 = new byte[16];
        Buffer.BlockCopy(iv, encrypt ? 0 : 16, prev0, 0, 16);
        Buffer.BlockCopy(iv, encrypt ? 16 : 0, prev1, 0, 16);

        var block = new byte[16];
        for (var off = 0; off < input.Length; off += 16)
        {
            for (var j = 0; j < 16; j++)
            {
                block[j] = (byte)(input[off + j] ^ prev0[j]);
            }

            cryptor.TransformBlock(block, 0, 16, block, 0);
            for (var j = 0; j < 16; j++)
            {
                var outByte = (byte)(block[j] ^ prev1[j]);
                output[off + j] = outByte;
                prev0[j] = outByte;
                prev1[j] = input[off + j];
            }
        }

        return output;
    }

    private sealed class StubMissAuthKeyStore(bool authoritative) : IAuthKeyStore
    {
        public ValueTask<byte[]?> GetAuthKeyAsync(long authKeyId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<byte[]?>(null);

        public ValueTask SetAuthKeyAsync(long authKeyId, byte[] authKeyData, bool isPermanent, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask<AuthKeyLookupResult> ResolveAuthKeyAsync(long authKeyId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new AuthKeyLookupResult(null, IsAuthoritativeMiss: authoritative));
    }

    private static byte[] Serialize(TlValue v)
    {
        var w = new TlBinaryWriter();
        w.WriteValue(v);
        return w.ToArray();
    }
}
