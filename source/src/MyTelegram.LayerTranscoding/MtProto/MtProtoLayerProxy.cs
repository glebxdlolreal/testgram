using MyTelegram.LayerTranscoding.Codec;
using MyTelegram.LayerTranscoding.Schema;
using MyTelegram.LayerTranscoding.Transcoding;

namespace MyTelegram.LayerTranscoding.MtProto;

public readonly record struct InboundProxyResult(EncryptedMessage Message, bool AuthKeyNotFound, long PushSessionId = 0);

public sealed record PendingRpcInfo(
    int ClientLayer,
    string? ClientMethodName,
    string? ClientReturnType,
    string? CanonicalReturnType,
    int? SyntheticErrorCode,
    string? SyntheticErrorMessage,
    long CreatedAtMs);

/// <summary>
/// Intercepts encrypted MTProto messages on GatewayServer ingress and egress,
/// transparently transcoding between any client layer (Layers 2..237) and Canonical Layer 237.
/// </summary>
public sealed class MtProtoLayerProxy(
    MtProtoEnvelopeCrypto crypto,
    LayerTranscoder transcoder,
    IAuthKeyStore authKeyStore,
    ISessionLayerStore layerStore,
    ILogger<MtProtoLayerProxy> logger)
{
    private const int GzipThresholdBytes = 1024;
    private const long PendingRpcTtlMs = 5 * 60 * 1000;
    private const int MaxPendingRpcsBeforeSweep = 4096;

    private readonly ConcurrentDictionary<(long AuthKeyId, long MsgId), PendingRpcInfo> _pendingRpcs = new();
    private long _lastSweepMs = Environment.TickCount64;

    public bool Enabled { get; set; } = true;

    public async ValueTask<EncryptedMessage> TransformClientToServerAsync(
        EncryptedMessage message,
        CancellationToken cancellationToken = default)
    {
        var res = await TransformClientToServerWithStatusAsync(message, cancellationToken).ConfigureAwait(false);
        return res.Message;
    }

    public async ValueTask<InboundProxyResult> TransformClientToServerWithStatusAsync(
        EncryptedMessage message,
        CancellationToken cancellationToken = default)
    {
        if (!Enabled || message.AuthKeyId == 0 || message.MsgKey.Length != 16 || message.EncryptedData.Length < 48)
        {
            return new InboundProxyResult(message, AuthKeyNotFound: false);
        }

        var lookup = await authKeyStore.ResolveAuthKeyAsync(message.AuthKeyId, cancellationToken).ConfigureAwait(false);
        var authKey = lookup.KeyData;
        if (authKey == null)
        {
            if (lookup.IsAuthoritativeMiss)
            {
                logger.LogInformation(
                    "AuthKeyId={AuthKeyId:x} (ConnectionId={ConnectionId}) not found in gateway cache or permanent store; returning -404 so client renegotiates PFS temp key",
                    message.AuthKeyId,
                    message.ConnectionId);
                return new InboundProxyResult(message, AuthKeyNotFound: true);
            }

            return new InboundProxyResult(message, AuthKeyNotFound: false);
        }

        if (!crypto.TryDecrypt(authKey, message.MsgKey.Span, message.EncryptedData.Span, MtProtoDirection.ClientToServer, out var envelope))
        {
            return new InboundProxyResult(message, AuthKeyNotFound: false);
        }

        // Only expose authenticated v2 heartbeats. File connections cannot be push routes.
        var pushSession = !envelope.IsMtProto1 && message.ConnectionType != ConnectionType.Media &&
                          IsPushHeartbeat(envelope.MessageData) ? envelope.SessionId : 0;
        var currentLayer = await layerStore.GetLayerAsync(message.AuthKeyId, envelope.SessionId, cancellationToken).ConfigureAwait(false)
            ?? transcoder.Registry.CanonicalLayer;

        if (envelope.IsMtProto1)
        {
            await layerStore.SetLayerAsync(message.AuthKeyId, envelope.SessionId, currentLayer, isMtProto1: true, cancellationToken).ConfigureAwait(false);
        }

        var (changed, newPayload, updatedLayer) = await ProcessInboundMessageAsync(
            message.AuthKeyId,
            envelope.SessionId,
            envelope.MessageId,
            envelope.MessageData,
            currentLayer,
            envelope.IsMtProto1,
            cancellationToken).ConfigureAwait(false);

        if (updatedLayer != currentLayer && transcoder.Registry.IsValidLayer(updatedLayer))
        {
            await layerStore.SetLayerAsync(message.AuthKeyId, envelope.SessionId, updatedLayer, envelope.IsMtProto1, cancellationToken).ConfigureAwait(false);
        }

        // Fast-path: if payload didn't change and packet was already MTProto 2.0, forward original ciphertext untouched!
        if (!changed && !envelope.IsMtProto1)
        {
            return new InboundProxyResult(message, AuthKeyNotFound: false, pushSession);
        }

        var newEnvelope = envelope with { MessageData = newPayload, IsMtProto1 = false };
        var (newMsgKey, newEncrypted) = crypto.EncryptV2Parts(authKey, newEnvelope, MtProtoDirection.ClientToServer);

        return new InboundProxyResult(
            message with
            {
                MsgKey = newMsgKey,
                EncryptedData = newEncrypted,
                MemoryOwner = null
            },
            AuthKeyNotFound: false, pushSession);
    }

    // Android tgnet sends ping_delay_disconnect(420) on its dedicated push socket.
    // The transport can bundle the ping with msgs_ack. Never inspect nested RPC arguments.
    public static bool IsPushHeartbeat(ReadOnlySpan<byte> data)
    {
        static bool Ping(ReadOnlySpan<byte> body) => body.Length == 16 &&
            BinaryPrimitives.ReadUInt32LittleEndian(body) == 0xf3427b8c &&
            BinaryPrimitives.ReadInt32LittleEndian(body[12..]) == 420;
        if (Ping(data)) return true;
        if (data.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(data) != MtProtoServiceMessages.MsgContainer)
            return false;
        var count = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        if (count is < 1 or > 2048) return false;
        data = data[8..];
        var found = false;
        for (var i = 0; i < count; i++)
        {
            if (data.Length < 16) return false;
            var length = BinaryPrimitives.ReadInt32LittleEndian(data[12..]);
            data = data[16..];
            if (length < 4 || length > data.Length) return false;
            found |= Ping(data[..length]);
            data = data[length..];
        }
        return found && data.IsEmpty;
    }

    public async ValueTask<EncryptedMessageResponse> TransformServerToClientAsync(
        EncryptedMessageResponse response,
        CancellationToken cancellationToken = default)
    {
        if (!Enabled || response.AuthKeyId == 0 || response.Data.Length < 8 + 16 + 48)
        {
            return response;
        }

        // Fast-path zero-copy bypass when this auth key has never negotiated a non-canonical layer
        // and has no synthetic error pending (resolves cold-start state from Redis once after gateway restart).
        if (!await layerStore.MayRequireEgressTranscodingAsync(response.AuthKeyId, cancellationToken).ConfigureAwait(false))
        {
            return response;
        }

        var packetAuthKeyId = BinaryPrimitives.ReadInt64LittleEndian(response.Data.Span[..8]);
        if (packetAuthKeyId != response.AuthKeyId)
        {
            return response;
        }

        var authKey = await authKeyStore.GetAuthKeyAsync(response.AuthKeyId, cancellationToken).ConfigureAwait(false);
        if (authKey == null)
        {
            return response;
        }

        var span = response.Data.Span;
        if (!crypto.TryDecrypt(authKey, span.Slice(8, 16), span[24..], MtProtoDirection.ServerToClient, out var envelope))
        {
            return response;
        }

        var clientLayer = await layerStore.GetLayerAsync(response.AuthKeyId, envelope.SessionId, cancellationToken).ConfigureAwait(false)
            ?? transcoder.Registry.CanonicalLayer;
        var useMtProto1 = layerStore.IsMtProto1Session(response.AuthKeyId, envelope.SessionId);

        var (changed, newPayload) = ProcessOutboundMessage(
            response.AuthKeyId,
            envelope.MessageData,
            clientLayer);

        if (!changed && !useMtProto1)
        {
            return response;
        }

        var newEnvelope = envelope with { MessageData = newPayload };
        var reEncryptedPacket = crypto.EncryptPacket(
            response.AuthKeyId,
            authKey,
            newEnvelope,
            MtProtoDirection.ServerToClient,
            useMtProto1: useMtProto1);

        return response with
        {
            Data = reEncryptedPacket,
            MemoryOwner = null
        };
    }

    private async ValueTask<(bool Changed, byte[] Payload, int UpdatedLayer)> ProcessInboundMessageAsync(
        long authKeyId,
        long sessionId,
        long msgId,
        byte[] payload,
        int currentLayer,
        bool isMtProto1,
        CancellationToken cancellationToken)
    {
        if (payload.Length < 4)
        {
            return (false, payload, currentLayer);
        }

        var cid = BinaryPrimitives.ReadUInt32LittleEndian(payload);

        // Pass-through MTProto service messages (msgs_ack, ping, msg_resend_req, bindTempAuthKey, ...)
        if (MtProtoServiceMessages.IsPassThrough(cid))
        {
            return (false, payload, currentLayer);
        }

        // msg_container#73f1f8dc: process entries strictly in order so invokeWithLayer in entry 0
        // updates the active layer for entry 1 in the very same container!
        if (cid == MtProtoServiceMessages.MsgContainer)
        {
            return await ProcessInboundContainerAsync(authKeyId, sessionId, payload, currentLayer, isMtProto1, cancellationToken).ConfigureAwait(false);
        }

        // gzip_packed#3072cfa1: unwrap and process inner payload
        if (cid == MtProtoServiceMessages.GzipPacked)
        {
            try
            {
                var r = new TlBinaryReader(payload);
                _ = r.ReadUInt32();
                var unpacked = TlBinaryReader.Gunzip(r.ReadBytes());
                var (innerChanged, newInner, newLayer) = await ProcessInboundMessageAsync(
                    authKeyId, sessionId, msgId, unpacked, currentLayer, isMtProto1, cancellationToken).ConfigureAwait(false);
                if (!innerChanged)
                {
                    return (false, payload, newLayer);
                }

                var reWrapped = newInner.Length > GzipThresholdBytes
                    ? TlBinaryWriter.WrapGzipPacked(newInner)
                    : newInner;
                return (true, reWrapped, newLayer);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to unpack inbound gzip_packed message for authKeyId={AuthKeyId:x}", authKeyId);
                return (false, payload, currentLayer);
            }
        }

        // Detect layer from invokeWithLayer / invokeWithLayer2..18 (or legacy initConnection without wrapper)
        var detectedLayer = transcoder.DetectLayerInWrapperChain(payload);
        var effectiveLayer = detectedLayer ?? currentLayer;

        // If client explicitly declared Layer 237 (canonical), persist it and check if payload needs no rewrite
        if (detectedLayer.HasValue && transcoder.Registry.IsValidLayer(detectedLayer.Value))
        {
            await layerStore.SetLayerAsync(authKeyId, sessionId, detectedLayer.Value, isMtProto1, cancellationToken).ConfigureAwait(false);
            currentLayer = detectedLayer.Value;
        }

        // Fast-path: client is on canonical layer 237 and payload constructor(s) are natively valid in canonical schema
        if (effectiveLayer == transcoder.Registry.CanonicalLayer
            && transcoder.IsValidInCanonicalSchema(payload))
        {
            return (false, payload, currentLayer);
        }

        try
        {
            var res = transcoder.TranscodeRequestToCanonical(payload, currentLayer);
            if (!res.Success)
            {
                return (false, payload, currentLayer);
            }

            if (res.SyntheticErrorCode.HasValue)
            {
                RecordPendingRpc(authKeyId, msgId, new PendingRpcInfo(
                    ClientLayer: currentLayer,
                    ClientMethodName: res.ClientMethodName,
                    ClientReturnType: res.ClientReturnType,
                    CanonicalReturnType: null,
                    SyntheticErrorCode: res.SyntheticErrorCode,
                    SyntheticErrorMessage: res.SyntheticErrorMessage,
                    CreatedAtMs: Environment.TickCount64));
                layerStore.MarkNeedsEgressInterception(authKeyId);

                logger.LogInformation(
                    "Synthesizing RPC error {ErrorCode} {ErrorMessage} for authKeyId={AuthKeyId:x}, layer={Layer}, method={Method}",
                    res.SyntheticErrorCode.Value,
                    res.SyntheticErrorMessage,
                    authKeyId,
                    res.DetectedClientLayer ?? currentLayer,
                    res.ClientMethodName ?? $"0x{cid:x8}");

                // Substitute safe read-only carrier so SessionServer maintains monotonic seq_no / msg_id.
                return (true, MtProtoServiceMessages.HelpGetConfigCarrierBytes, currentLayer);
            }

            var rpcLayer = res.DetectedClientLayer ?? currentLayer;
            if (rpcLayer != transcoder.Registry.CanonicalLayer)
            {
                layerStore.MarkNeedsEgressInterception(authKeyId);
            }

            RecordPendingRpc(authKeyId, msgId, new PendingRpcInfo(
                ClientLayer: rpcLayer,
                ClientMethodName: res.ClientMethodName,
                ClientReturnType: res.ClientReturnType,
                CanonicalReturnType: res.CanonicalReturnType,
                SyntheticErrorCode: null,
                SyntheticErrorMessage: null,
                CreatedAtMs: Environment.TickCount64));

            if (res.CanonicalBytes!.AsSpan().SequenceEqual(payload))
            {
                return (false, payload, rpcLayer);
            }

            return (true, res.CanonicalBytes!, rpcLayer);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to transcode inbound RPC 0x{Cid:x8} for authKeyId={AuthKeyId:x}, layer={Layer}; passing through",
                cid,
                authKeyId,
                effectiveLayer);
            return (false, payload, currentLayer);
        }
    }

    private async ValueTask<(bool Changed, byte[] Payload, int UpdatedLayer)> ProcessInboundContainerAsync(
        long authKeyId,
        long sessionId,
        byte[] containerBytes,
        int currentLayer,
        bool isMtProto1,
        CancellationToken cancellationToken)
    {
        var rawEntries = ParseContainerEntries(containerBytes);
        if (rawEntries == null)
        {
            return (false, containerBytes, currentLayer);
        }

        var entries = new List<(long MsgId, int SeqNo, byte[] Body)>(rawEntries.Count);
        var anyChanged = false;
        var activeLayer = currentLayer;

        foreach (var (entryMsgId, entrySeqNo, entryBody) in rawEntries)
        {
            var (entryChanged, newEntryBody, updatedLayer) = await ProcessInboundMessageAsync(
                authKeyId,
                sessionId,
                entryMsgId,
                entryBody,
                activeLayer,
                isMtProto1,
                cancellationToken).ConfigureAwait(false);

            activeLayer = updatedLayer;
            if (entryChanged)
            {
                anyChanged = true;
            }

            entries.Add((entryMsgId, entrySeqNo, newEntryBody));
        }

        if (!anyChanged)
        {
            return (false, containerBytes, activeLayer);
        }

        return (true, SerializeContainer(entries), activeLayer);
    }

    private static List<(long MsgId, int SeqNo, byte[] Body)>? ParseContainerEntries(byte[] containerBytes)
    {
        var r = new TlBinaryReader(containerBytes);
        _ = r.ReadUInt32(); // 0x73f1f8dc
        var count = r.ReadInt32();
        if (count < 0 || count > 2048)
        {
            return null;
        }

        var rawEntries = new List<(long MsgId, int SeqNo, byte[] Body)>(count);
        for (var i = 0; i < count; i++)
        {
            var entryMsgId = r.ReadInt64();
            var entrySeqNo = r.ReadInt32();
            var entryLen = r.ReadInt32();
            if (entryLen < 0 || entryLen > r.Remaining)
            {
                return null;
            }

            var entryBody = r.ReadFixedBytes(entryLen);
            rawEntries.Add((entryMsgId, entrySeqNo, entryBody));
        }

        return rawEntries;
    }

    private (bool Changed, byte[] Payload) ProcessOutboundMessage(
        long authKeyId,
        byte[] payload,
        int clientLayer)
    {
        if (payload.Length < 4)
        {
            return (false, payload);
        }

        var cid = BinaryPrimitives.ReadUInt32LittleEndian(payload);

        if (MtProtoServiceMessages.IsPassThrough(cid))
        {
            return (false, payload);
        }

        if (cid == MtProtoServiceMessages.MsgContainer)
        {
            return ProcessOutboundContainer(authKeyId, payload, clientLayer);
        }

        if (cid == MtProtoServiceMessages.GzipPacked)
        {
            try
            {
                var r = new TlBinaryReader(payload);
                _ = r.ReadUInt32();
                var unpacked = TlBinaryReader.Gunzip(r.ReadBytes());
                var (innerChanged, newInner) = ProcessOutboundMessage(authKeyId, unpacked, clientLayer);
                if (!innerChanged)
                {
                    return (false, payload);
                }

                var rePacked = MaybeGzip(newInner);
                return (true, rePacked);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to unpack outbound gzip_packed for authKeyId={AuthKeyId:x}", authKeyId);
                return (false, payload);
            }
        }

        if (cid == MtProtoServiceMessages.RpcResult)
        {
            return ProcessOutboundRpcResult(authKeyId, payload, clientLayer);
        }

        // Unsolicited server push (Updates / UpdateShort / UpdateShortMessage / UpdateShortChatMessage / ...)
        if (clientLayer == transcoder.Registry.CanonicalLayer)
        {
            return (false, payload);
        }

        try
        {
            var transcodedPush = transcoder.TranscodePushToClient(payload, clientLayer);
            return (true, MaybeGzip(transcodedPush));
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to transcode outbound push 0x{Cid:x8} to layer {Layer} for authKeyId={AuthKeyId:x}",
                cid,
                clientLayer,
                authKeyId);
            return (false, payload);
        }
    }

    private (bool Changed, byte[] Payload) ProcessOutboundContainer(
        long authKeyId,
        byte[] containerBytes,
        int clientLayer)
    {
        var r = new TlBinaryReader(containerBytes);
        _ = r.ReadUInt32();
        var count = r.ReadInt32();
        if (count < 0 || count > 2048)
        {
            return (false, containerBytes);
        }

        var entries = new List<(long MsgId, int SeqNo, byte[] Body)>(count);
        var anyChanged = false;

        for (var i = 0; i < count; i++)
        {
            var entryMsgId = r.ReadInt64();
            var entrySeqNo = r.ReadInt32();
            var entryLen = r.ReadInt32();
            if (entryLen < 0 || entryLen > r.Remaining)
            {
                return (false, containerBytes);
            }

            var entryBody = r.ReadFixedBytes(entryLen);
            var (entryChanged, newBody) = ProcessOutboundMessage(authKeyId, entryBody, clientLayer);
            if (entryChanged)
            {
                anyChanged = true;
            }

            entries.Add((entryMsgId, entrySeqNo, newBody));
        }

        if (!anyChanged)
        {
            return (false, containerBytes);
        }

        return (true, SerializeContainer(entries));
    }

    private (bool Changed, byte[] Payload) ProcessOutboundRpcResult(
        long authKeyId,
        byte[] rpcResultBytes,
        int fallbackClientLayer)
    {
        if (rpcResultBytes.Length < 16)
        {
            return (false, rpcResultBytes);
        }

        var reqMsgId = BinaryPrimitives.ReadInt64LittleEndian(rpcResultBytes.AsSpan(4, 8));
        var resultBody = rpcResultBytes.AsSpan(12);

        _pendingRpcs.TryRemove((authKeyId, reqMsgId), out var pending);

        // Synthetic error path (e.g. 400 CONNECTION_LAYER_INVALID / 400 METHOD_INVALID)
        if (pending?.SyntheticErrorCode is int errCode)
        {
            var errMsg = pending.SyntheticErrorMessage ?? "METHOD_INVALID";
            var w = new TlBinaryWriter(32 + errMsg.Length);
            w.WriteUInt32(MtProtoServiceMessages.RpcResult);
            w.WriteInt64(reqMsgId);
            w.WriteUInt32(MtProtoServiceMessages.RpcError);
            w.WriteInt32(errCode);
            w.WriteString(errMsg);
            return (true, w.ToArray());
        }

        var targetLayer = pending?.ClientLayer ?? fallbackClientLayer;
        if (targetLayer == transcoder.Registry.CanonicalLayer)
        {
            return (false, rpcResultBytes);
        }

        // Unpack gzip_packed inside rpc_result if present
        ReadOnlySpan<byte> innerResult = resultBody;
        var innerCid = BinaryPrimitives.ReadUInt32LittleEndian(innerResult);
        if (innerCid == MtProtoServiceMessages.GzipPacked)
        {
            var r = new TlBinaryReader(innerResult);
            _ = r.ReadUInt32();
            innerResult = TlBinaryReader.Gunzip(r.ReadBytes());
            if (innerResult.Length < 4)
            {
                return (false, rpcResultBytes);
            }

            innerCid = BinaryPrimitives.ReadUInt32LittleEndian(innerResult);
        }

        // Pass through rpc_error and invariant primitives untouched
        if (innerCid == MtProtoServiceMessages.RpcError || MtProtoServiceMessages.IsPassThrough(innerCid))
        {
            return (false, rpcResultBytes);
        }

        try
        {
            var transcodedResult = transcoder.TranscodeRpcResultToClient(
                innerResult,
                targetLayer,
                pending?.ClientMethodName,
                pending?.ClientReturnType,
                pending?.CanonicalReturnType);

            if (transcodedResult.AsSpan().SequenceEqual(innerResult))
            {
                return (false, rpcResultBytes);
            }

            var finalResult = MaybeGzip(transcodedResult);
            var w = new TlBinaryWriter(12 + finalResult.Length);
            w.WriteUInt32(MtProtoServiceMessages.RpcResult);
            w.WriteInt64(reqMsgId);
            w.WriteRawBytes(finalResult);
            return (true, w.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to transcode rpc_result for method={Method}, reqMsgId={ReqMsgId}, targetLayer={Layer}",
                pending?.ClientMethodName ?? "unknown",
                reqMsgId,
                targetLayer);
            return (false, rpcResultBytes);
        }
    }

    private static byte[] SerializeContainer(List<(long MsgId, int SeqNo, byte[] Body)> entries)
    {
        var total = 8;
        foreach (var e in entries)
        {
            total += 16 + e.Body.Length;
        }

        var w = new TlBinaryWriter(total);
        w.WriteUInt32(MtProtoServiceMessages.MsgContainer);
        w.WriteInt32(entries.Count);
        foreach (var (msgId, seqNo, body) in entries)
        {
            w.WriteInt64(msgId);
            w.WriteInt32(seqNo);
            w.WriteInt32(body.Length);
            w.WriteRawBytes(body);
        }

        return w.ToArray();
    }

    private static byte[] MaybeGzip(byte[] data)
    {
        if (data.Length <= GzipThresholdBytes)
        {
            return data;
        }

        if (data.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(data) == MtProtoServiceMessages.GzipPacked)
        {
            return data;
        }

        var packed = TlBinaryWriter.WrapGzipPacked(data);
        return packed.Length < data.Length ? packed : data;
    }

    private void RecordPendingRpc(long authKeyId, long msgId, PendingRpcInfo info)
    {
        _pendingRpcs[(authKeyId, msgId)] = info;

        var now = Environment.TickCount64;
        if (_pendingRpcs.Count > MaxPendingRpcsBeforeSweep || now - _lastSweepMs > 60_000)
        {
            _lastSweepMs = now;
            foreach (var kvp in _pendingRpcs)
            {
                if (now - kvp.Value.CreatedAtMs > PendingRpcTtlMs)
                {
                    _pendingRpcs.TryRemove(kvp.Key, out _);
                }
            }
        }
    }
}
