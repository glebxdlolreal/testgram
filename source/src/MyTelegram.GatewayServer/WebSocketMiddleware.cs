using System.Buffers.Binary;

namespace MyTelegram.GatewayServer;

public class WebSocketMiddleware(
    IMtpMessageParser messageParser,
    IMtpMessageDispatcher messageDispatcher,
    IClientManager clientManager,
    IClientDataSender clientDataSender,
    ILogger<WebSocketMiddleware> logger,
    IHostApplicationLifetime applicationLifetime,
    IMessageQueueProcessor<ClientDisconnectedEvent> messageQueueProcessor)
    : IMiddleware, ITransientDependency
{
    private readonly string[] _allowedWsPaths = ["/apiws", "/apiw1", "/apiws_premium", "/apiws_test"];
    private static readonly TimeSpan FirstPacketTimeout = TimeSpan.FromSeconds(20);
    private readonly string _subProtocol = "binary";
    private volatile bool _isWebSocketConnected;

    public async Task InvokeAsync(HttpContext context,
        RequestDelegate next)
    {
        if (context.WebSockets.IsWebSocketRequest)
        {
            if (_allowedWsPaths.Contains(context.Request.Path.Value ?? string.Empty))
            {
                using var webSocket = await context.WebSockets.AcceptWebSocketAsync(_subProtocol);
                _isWebSocketConnected = true;

                var proxyProtocolFeature = context.Features.Get<ProxyProtocolFeature>();
                var remoteIp = context.Connection.RemoteIpAddress;
                // Map IPv4-mapped IPv6 (::ffff:1.2.3.4) back to plain IPv4 so saved
                // session metadata doesn't show the ::ffff: prefix in clients.
                if (remoteIp != null && remoteIp.IsIPv4MappedToIPv6)
                {
                    remoteIp = remoteIp.MapToIPv4();
                }
                var clientIp = remoteIp?.ToString() ?? string.Empty;
                if (proxyProtocolFeature != null)
                {
                    var sourceIp = proxyProtocolFeature.SourceIp;
                    if (sourceIp.IsIPv4MappedToIPv6)
                    {
                        sourceIp = sourceIp.MapToIPv4();
                    }
                    clientIp = sourceIp.ToString();
                }

                var connectionTypeFeature = context.Features.Get<ConnectionTypeFeature>();

                var clientData = new ClientData
                {
                    ConnectionId = context.Connection.Id,
                    WebSocket = webSocket,
                    ClientType = ClientType.WebSocket,
                    ClientIp = clientIp,
                    ConnectionType = connectionTypeFeature?.ConnectionType ?? ConnectionType.Generic,
                    DcId = connectionTypeFeature?.DcId ?? 0
                };
                clientManager.AddClient(context.Connection.Id, clientData);

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(
                    context.RequestAborted,
                    applicationLifetime.ApplicationStopping);
                await ProcessWebSocketAsync(webSocket, clientData, cts.Token);
            }
            else
            {
                logger.RequestPathNotAllowed(context.Request.Path.Value ?? string.Empty);
                context.Response.StatusCode = StatusCodes.Status404NotFound;
            }
        }
        else
        {
            await next(context);
        }
    }

    private void EnqueueGatewayQuickAckIfNeeded(ClientData clientData, EncryptedMessage encryptedMessage)
    {
        if (encryptedMessage.MsgKey.Length < 4 || clientData.WebSocket == null || !_isWebSocketConnected)
        {
            return;
        }

        if (!clientData.TransportState.QuickAck.OnRequested())
        {
            // Too many unanswered requests: process the payload but do not acknowledge it.
            encryptedMessage.QuickAckRequested = false;
            logger.TooManyPendingQuickAcks(clientData.ConnectionId);
            return;
        }

        var token = BinaryPrimitives.ReadUInt32LittleEndian(encryptedMessage.MsgKey.Span) | MtpQuickAckTracker.TokenFlag;
        if (clientData.TransportState.QuickAck.TryAccept(token) != QuickAckAcceptResult.Accepted)
        {
            return;
        }

        if (!clientData.TryEnqueueOutbound(new OutboundMessageItem(token), out var isOverflow) && isOverflow)
        {
            logger.OutgoingQueueFull(clientData.ConnectionId);
            clientData.Abort();
        }
    }

    private Task ProcessDataAsync(IMtpMessage mtpMessage,
        ClientData clientData,
        CancellationToken cancellationToken)
    {
        if (mtpMessage is EncryptedMessage encryptedMessage)
        {
            if (!clientData.TryTrackInboundAuthKeyId(encryptedMessage.AuthKeyId))
            {
                encryptedMessage.MemoryOwner?.Dispose();
                throw new MtpTransportException("Too many distinct auth key IDs on a single connection.");
            }

            if (encryptedMessage.QuickAckRequested)
            {
                EnqueueGatewayQuickAckIfNeeded(clientData, encryptedMessage);
            }
        }

        if (clientData.IsFirstPacketParsed)
        {
            mtpMessage.ConnectionId = clientData.ConnectionId;
            mtpMessage.ClientIp = clientData.ClientIp;
            mtpMessage.DcId = clientData.DcId;
            mtpMessage.ConnectionType = clientData.ConnectionType;

            return messageDispatcher.DispatchAsync(mtpMessage, cancellationToken);
        }

        return Task.CompletedTask;
    }

    private async Task ProcessWebSocketAsync(WebSocket webSocket,
        ClientData clientData,
        CancellationToken cancellationToken)
    {
        using var localCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var linkedToken = localCts.Token;

        var pipe = new Pipe();
        var writeTask = WritePipeAsync(webSocket, pipe.Writer, linkedToken);
        var readTask = ReadPipeAsync(pipe.Reader, clientData, linkedToken);
        var processOutboundTask = ProcessOutboundQueueAsync(clientData, linkedToken);
        _ = AbortIfFirstPacketNotReceivedAsync(webSocket, clientData, linkedToken);

        try
        {
            // The receive side ends when the client disconnects or sends invalid data.
            await Task.WhenAll(writeTask, readTask);
        }
        catch (Exception ex)
        {
            logger.WebSocketReceiveLoopFailed(ex, clientData.ConnectionId);
        }

        _isWebSocketConnected = false;
        clientManager.RemoveClient(clientData.ConnectionId);
        await localCts.CancelAsync();
        clientData.OutboundQueue.Writer.TryComplete();

        try
        {
            await processOutboundTask;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.WebSocketSendLoopFailed(ex, clientData.ConnectionId);
        }
        finally
        {
            clientData.CompleteAndDrainOutboundQueue();
        }

        clientData.TransportState.QuickAck.Reset();
        // Connections that never sent an encrypted message are unknown to the session server and are not reported.
        foreach (var authKeyId in clientData.GetAuthKeyIdsToNotifyOnClose())
        {
            messageQueueProcessor.Enqueue(new ClientDisconnectedEvent(clientData.ConnectionId, authKeyId, 0),
                authKeyId);
        }
    }

    private async Task AbortIfFirstPacketNotReceivedAsync(WebSocket webSocket,
        ClientData clientData,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(FirstPacketTimeout, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!clientData.IsFirstPacketParsed)
        {
            // Same limit as the TCP transport: idle connections without a transport header are not kept open.
            logger.WebSocketClosedOnTransportError(clientData.ConnectionId, "The first packet was not received in time.");
            webSocket.Abort();
        }
    }

    private async Task ProcessOutboundQueueAsync(ClientData clientData, CancellationToken cancellationToken)
    {
        var queue = clientData.OutboundQueue;
        var quickAckBuffer = new byte[MtpMessageEncoder.MaxQuickAckLength];

        while (await queue.Reader.WaitToReadAsync(cancellationToken) && _isWebSocketConnected)
        {
            while (queue.Reader.TryRead(out var item))
            {
                clientData.ReleaseOutboundBytes(item.ByteLength);
                try
                {
                    switch (item.Kind)
                    {
                        case OutboundMessageKind.Encrypted:
                        {
                            var response = item.Encrypted!;
                            var encodedBytes =
                                ArrayPool<byte>.Shared.Rent(clientDataSender.GetEncodedDataMaxLength(response.Data.Length));
                            try
                            {
                                clientManager.UpdateAuthKeyId(clientData, response.AuthKeyId, clientData.ConnectionId);
                                var totalCount = clientDataSender.EncodeData(response, clientData, encodedBytes);
                                await clientData.WebSocket!.SendAsync(encodedBytes.AsMemory()[..totalCount],
                                    WebSocketMessageType.Binary, true, cancellationToken);
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(encodedBytes);
                            }

                            break;
                        }
                        case OutboundMessageKind.Unencrypted:
                        {
                            var response = item.Unencrypted!;
                            var encodedBytes =
                                ArrayPool<byte>.Shared.Rent(clientDataSender.GetEncodedDataMaxLength(response.Data.Length));
                            try
                            {
                                var totalCount = clientDataSender.EncodeData(response, clientData, encodedBytes);
                                await clientData.WebSocket!.SendAsync(encodedBytes.AsMemory()[..totalCount],
                                    WebSocketMessageType.Binary, true, cancellationToken);
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(encodedBytes);
                            }

                            break;
                        }
                        case OutboundMessageKind.QuickAck:
                        {
                            var totalCount = clientDataSender.EncodeQuickAck(clientData, item.QuickAckToken, quickAckBuffer);
                            if (totalCount > 0)
                            {
                                await clientData.WebSocket!.SendAsync(quickAckBuffer.AsMemory()[..totalCount],
                                    WebSocketMessageType.Binary, true, cancellationToken);
                                logger.QuickAckSent(clientData.ConnectionId, item.QuickAckToken);
                            }

                            break;
                        }
                    }
                }
                finally
                {
                    item.DisposeMemoryOwner();
                }
            }
        }
    }

    private async Task ReadPipeAsync(PipeReader reader,
        ClientData clientData,
        CancellationToken cancellationToken)
    {
        try
        {
            while (_isWebSocketConnected && !cancellationToken.IsCancellationRequested)
            {
                var result = await reader.ReadAsync(cancellationToken);
                var buffer = result.Buffer;
                if (result.IsCanceled)
                {
                    break;
                }

                try
                {
                    if (!buffer.IsEmpty)
                    {
                        if (!clientData.IsFirstPacketParsed)
                        {
                            messageParser.ProcessFirstUnencryptedPacket(ref buffer, clientData);
                        }

                        while (messageParser.TryParse(ref buffer, clientData, out var mtpMessage))
                        {
                            try
                            {
                                await ProcessDataAsync(mtpMessage, clientData, cancellationToken);
                            }
                            catch (OperationCanceledException)
                            {
                                mtpMessage.MemoryOwner?.Dispose();
                                throw;
                            }
                        }
                    }
                }
                finally
                {
                    reader.AdvanceTo(buffer.Start, buffer.End);
                }

                if (result.IsCompleted)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (MtpTransportException ex)
        {
            logger.WebSocketClosedOnTransportError(clientData.ConnectionId, ex.Message);
            // Stops WritePipeAsync (ReceiveAsync fails once the socket is aborted).
            clientData.WebSocket?.Abort();
        }
        catch (Exception ex)
        {
            logger.WebSocketDataProcessingFailed(ex, clientData.ConnectionId);
            clientData.WebSocket?.Abort();
        }
        finally
        {
            await reader.CompleteAsync();
        }
    }

    private async Task WritePipeAsync(WebSocket webSocket,
        PipeWriter writer,
        CancellationToken cancellationToken)
    {
        const int minimumBufferSize = 8192 * 2;
        try
        {
            while (webSocket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var memory = writer.GetMemory(minimumBufferSize);
                var receiveResult = await webSocket.ReceiveAsync(memory, cancellationToken);
                if (receiveResult.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (receiveResult.MessageType == WebSocketMessageType.Binary)
                {
                    writer.Advance(receiveResult.Count);
                    var flushResult = await writer.FlushAsync(cancellationToken);
                    if (flushResult.IsCompleted || flushResult.IsCanceled)
                    {
                        break;
                    }
                }
            }
        }
        catch (WebSocketException)
        {
            // The client disconnected without a close handshake, or the socket was aborted.
        }
        catch (OperationCanceledException)
        {
            // The socket was aborted or cancelled.
        }
        finally
        {
            await writer.CompleteAsync();
            _isWebSocketConnected = false;
        }
    }
}
