using System.Buffers.Binary;
using Microsoft.Extensions.Options;
using MyTelegram.GatewayServer.Configurations;

namespace MyTelegram.GatewayServer.Middlewares;

/// <summary>
/// HTTP / HTTPS MTProto transport middleware supporting <c>POST /api</c>, <c>POST /apiw1</c>,
/// and <c>POST /api_test</c> (plus <c>http_wait</c> long-poll response queuing).
/// <para>See https://corefork.telegram.org/mtproto/mtproto-transports#http</para>
/// </summary>
public sealed class MtProtoHttpMiddleware(
    IUnencryptedMessageParser unencryptedMessageParser,
    IEncryptedMessageParser encryptedMessageParser,
    IMtpMessageDispatcher messageDispatcher,
    IClientManager clientManager,
    IMtProtoHttpSessionStore httpSessionStore,
    IMessageIdHelper messageIdHelper,
    IOptions<MyTelegramGatewayServerOption> options,
    IGatewayKeyGuard guard,
    ILogger<MtProtoHttpMiddleware> logger) : IMiddleware
{
    private const int MaxHttpBodyBytes = 1024 * 1024 * 2; // 2 MiB max single HTTP MTProto POST
    private const int UnencryptedHeaderLength = 20;       // auth_key_id(8) + msg_id(8) + len(4)
    private static readonly HashSet<string> AllowedPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "/api",
        "/apiw1",
        "/api_test",
        "/api1",
        "/api2",
        "/api3",
        "/api4",
        "/api5"
    };

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        if (context.WebSockets.IsWebSocketRequest || !options.Value.HttpTransport.Enabled || !AllowedPaths.Contains(path))
        {
            await next(context);
            return;
        }

        if (HttpMethods.IsOptions(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        var body = await ReadRequestBodyAsync(context.Request, context.RequestAborted);
        if (body == null)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        if (body.Length < 8)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var authKeyId = BinaryPrimitives.ReadInt64LittleEndian(body);
        var error = authKeyId == 0 ? ReadOnlyMemory<byte>.Empty : guard.Check(authKeyId);
        if (!error.IsEmpty)
        {
            context.Response.ContentType = "application/octet-stream";
            await context.Response.Body.WriteAsync(error, context.RequestAborted);
            return;
        }
        IMtpMessage mtpMessage;
        try
        {
            mtpMessage = authKeyId == 0
                ? unencryptedMessageParser.Parse(body)
                : encryptedMessageParser.Parse(body);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Invalid MTProto HTTP body on {Path} ({Length} bytes)", path, body.Length);
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var clientIp = ResolveClientIp(context);
        var connectionTypeFeature = context.Features.Get<ConnectionTypeFeature>();
        var dcId = connectionTypeFeature?.DcId ?? options.Value.ThisDcId;
        var connectionType = connectionTypeFeature?.ConnectionType ?? ConnectionType.Generic;
        var connectionId = $"http-{context.Connection.Id}-{Guid.NewGuid():N}";

        var clientData = new ClientData
        {
            ConnectionId = connectionId,
            ClientType = ClientType.Http,
            ClientIp = clientIp,
            ConnectionType = connectionType,
            DcId = dcId,
            IsFirstPacketParsed = true,
            MtProtoType = ProtocolType.Intermediate
        };

        clientManager.AddClient(connectionId, clientData);
        if (authKeyId != 0)
        {
            clientManager.UpdateAuthKeyId(clientData, authKeyId, connectionId);
            httpSessionStore.RegisterAuthKey(authKeyId);
        }

        mtpMessage.ConnectionId = connectionId;
        mtpMessage.ClientIp = clientIp;
        mtpMessage.DcId = dcId;
        mtpMessage.ConnectionType = connectionType;

        var waitMs = Math.Clamp(options.Value.ResolveHttpWaitTimeoutMs(), 1_000, 60_000);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        timeoutCts.CancelAfter(waitMs);

        try
        {
            await messageDispatcher.DispatchAsync(mtpMessage, context.RequestAborted).ConfigureAwait(false);

            if (authKeyId == 0)
            {
                var unencryptedResponse = await WaitUnencryptedAsync(clientData, timeoutCts.Token).ConfigureAwait(false);
                if (unencryptedResponse == null)
                {
                    context.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
                    return;
                }

                try
                {
                    var raw = EncodeRawUnencrypted(unencryptedResponse);
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = "application/octet-stream";
                    context.Response.ContentLength = raw.Length;
                    await context.Response.Body.WriteAsync(raw, context.RequestAborted).ConfigureAwait(false);
                }
                finally
                {
                    unencryptedResponse.MemoryOwner?.Dispose();
                }

                return;
            }

            // Encrypted HTTP/http_wait: return immediately if an earlier response was queued for
            // this authKeyId, otherwise wait on both this request's channel and the authKeyId buffer.
            var encryptedResponse = await WaitEncryptedAsync(clientData, authKeyId, timeoutCts.Token).ConfigureAwait(false);
            if (encryptedResponse == null)
            {
                // Empty 200 OK lets long-polling http_wait clients immediately re-open the poll.
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = "application/octet-stream";
                context.Response.ContentLength = 0;
                return;
            }

            try
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = "application/octet-stream";
                error = guard.Check(authKeyId);
                if (error.IsEmpty) error = guard.CheckResponse(encryptedResponse);
                var payload = error.IsEmpty ? encryptedResponse.Data : error;
                context.Response.ContentLength = payload.Length;
                await context.Response.Body.WriteAsync(payload, context.RequestAborted).ConfigureAwait(false);
            }
            finally
            {
                encryptedResponse.MemoryOwner?.Dispose();
            }
        }
        finally
        {
            clientManager.RemoveClient(connectionId);

            // Complete the writer before draining so no concurrent enqueues arrive after forwarding leftovers.
            clientData.OutboundQueue.Writer.TryComplete();

            // Preserve any additional encrypted responses that arrived concurrently for this HTTP session
            // by forwarding them into the authKeyId's http_wait buffer for the next poll.
            while (clientData.OutboundQueue.Reader.TryRead(out var leftover))
            {
                clientData.ReleaseOutboundBytes(leftover.ByteLength);
                if (authKeyId != 0 &&
                    leftover.Kind == OutboundMessageKind.Encrypted &&
                    leftover.Encrypted != null &&
                    httpSessionStore.TryEnqueue(authKeyId, leftover.Encrypted))
                {
                    continue;
                }

                leftover.DisposeMemoryOwner();
            }
        }
    }

    private static async Task<UnencryptedMessageResponse?> WaitUnencryptedAsync(ClientData clientData, CancellationToken ct)
    {
        try
        {
            while (await clientData.OutboundQueue.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (clientData.OutboundQueue.Reader.TryRead(out var item))
                {
                    clientData.ReleaseOutboundBytes(item.ByteLength);
                    if (item.Kind == OutboundMessageKind.Unencrypted && item.Unencrypted != null)
                    {
                        return item.Unencrypted;
                    }

                    item.DisposeMemoryOwner();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }

        return null;
    }

    private async Task<EncryptedMessageResponse?> WaitEncryptedAsync(ClientData clientData, long authKeyId, CancellationToken ct)
    {
        if (httpSessionStore.TryDequeue(authKeyId, out var buffered))
        {
            return buffered;
        }

        while (clientData.OutboundQueue.Reader.TryRead(out var directItem))
        {
            clientData.ReleaseOutboundBytes(directItem.ByteLength);
            if (directItem.Kind == OutboundMessageKind.Encrypted && directItem.Encrypted != null)
            {
                return directItem.Encrypted;
            }

            directItem.DisposeMemoryOwner();
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var directTask = ReadDirectEncryptedAsync(clientData, linked.Token);
        var bufferedTask = httpSessionStore.WaitForResponseAsync(authKeyId, linked.Token).AsTask();

        var winner = await Task.WhenAny(directTask, bufferedTask).ConfigureAwait(false);
        await linked.CancelAsync().ConfigureAwait(false);

        var result = await winner.ConfigureAwait(false);
        var other = winner == directTask ? await bufferedTask.ConfigureAwait(false) : await directTask.ConfigureAwait(false);
        if (other != null)
        {
            if (result == null)
            {
                result = other;
            }
            else if (!httpSessionStore.TryEnqueue(authKeyId, other))
            {
                other.MemoryOwner?.Dispose();
            }
        }

        return result;
    }

    private static async Task<EncryptedMessageResponse?> ReadDirectEncryptedAsync(ClientData clientData, CancellationToken ct)
    {
        try
        {
            while (await clientData.OutboundQueue.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (clientData.OutboundQueue.Reader.TryRead(out var item))
                {
                    clientData.ReleaseOutboundBytes(item.ByteLength);
                    if (item.Kind == OutboundMessageKind.Encrypted && item.Encrypted != null)
                    {
                        return item.Encrypted;
                    }

                    item.DisposeMemoryOwner();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }

        return null;
    }

    private byte[] EncodeRawUnencrypted(UnencryptedMessageResponse response)
    {
        var raw = new byte[UnencryptedHeaderLength + response.Data.Length];
        BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(0, 8), 0);
        BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(8, 8), messageIdHelper.GenerateMessageId());
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(16, 4), response.Data.Length);
        response.Data.Span.CopyTo(raw.AsSpan(UnencryptedHeaderLength));
        return raw;
    }

    private static async Task<byte[]?> ReadRequestBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength is > MaxHttpBodyBytes)
        {
            return null;
        }

        using var ms = new MemoryStream(request.ContentLength is > 0 and <= MaxHttpBodyBytes
            ? (int)request.ContentLength.Value
            : 256);
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            int read;
            while ((read = await request.Body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > MaxHttpBodyBytes)
                {
                    return null;
                }

                ms.Write(buffer, 0, read);
            }

            return ms.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string ResolveClientIp(HttpContext context)
    {
        var proxyProtocolFeature = context.Features.Get<ProxyProtocolFeature>();
        if (proxyProtocolFeature != null)
        {
            var src = proxyProtocolFeature.SourceIp;
            if (src.IsIPv4MappedToIPv6) src = src.MapToIPv4();
            return src.ToString();
        }

        var remoteIp = context.Connection.RemoteIpAddress;
        if (remoteIp != null && remoteIp.IsIPv4MappedToIPv6)
        {
            remoteIp = remoteIp.MapToIPv4();
        }

        return remoteIp?.ToString() ?? string.Empty;
    }
}
