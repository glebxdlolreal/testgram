using System.Buffers.Binary;

namespace MyTelegram.GatewayServer;

public class WebSocketMiddleware(
    IMtpMessageParser messageParser,
    IMtpMessageDispatcher messageDispatcher,
    IClientManager clientManager,
    IClientDataSender clientDataSender,
    ILogger<WebSocketMiddleware> logger,
    IMessageQueueProcessor<ClientDisconnectedEvent> messageQueueProcessor)
    : IMiddleware, ITransientDependency
{
    private readonly string[] _allowedWsPaths = ["/apiws", "/apiw1", "/apiws_premium", "/apiws_test"];
    private readonly string _subProtocol = "binary";
    private bool _isWebSocketConnected;

    public async Task InvokeAsync(HttpContext context,
        RequestDelegate next)
    {
        if (context.WebSockets.IsWebSocketRequest)
        {
            if (_allowedWsPaths.Contains(context.Request.Path.Value ?? string.Empty))
            {
                var webSocket = await context.WebSockets.AcceptWebSocketAsync(_subProtocol);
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

                await ProcessWebSocketAsync(webSocket, clientData);
            }
            else
            {
                logger.LogWarning("Not allowed WebSocket path: {Path}", context.Request.Path);
            }
        }
        else
        {
            await next(context);
        }
    }

    private async Task ProcessSendUnencryptedDataAsync(ClientData clientData)
    {
        var queue = clientData.UnencryptedMessageResponseQueue;
        while (await queue.Reader.WaitToReadAsync() && _isWebSocketConnected)
        {
            while (queue.Reader.TryRead(out var response))
            {
                try
                {
                    if (!clientManager.TryGetClientData(clientData.ConnectionId, out var d))
                    {
                        logger.CachedClientInfoNotFound(clientData.ConnectionId);
                        continue;
                    }

                    var encodedBytes = ArrayPool<byte>.Shared.Rent(clientDataSender.GetEncodedDataMaxLength(response.Data.Length));
                    try
                    {
                        await clientData.SendLock.WaitAsync();
                        try
                        {
                            var totalCount = clientDataSender.EncodeData(response, d, encodedBytes);
                            await clientData.WebSocket!.SendAsync(encodedBytes.AsMemory()[..totalCount],
                                WebSocketMessageType.Binary, true, CancellationToken.None);
                        }
                        finally
                        {
                            clientData.SendLock.Release();
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(encodedBytes);
                    }
                }
                finally
                {
                    response.MemoryOwner?.Dispose();
                }
            }
        }
    }

    private async Task SendQuickAckIfNeededAsync(ClientData clientData, EncryptedMessage encryptedMessage)
    {
        if (encryptedMessage.MsgKey.Length < 4 || clientData.WebSocket == null || !_isWebSocketConnected)
        {
            return;
        }

        if (!clientData.TransportState.QuickAck.OnRequested())
        {
            return;
        }

        var token = BinaryPrimitives.ReadUInt32LittleEndian(encryptedMessage.MsgKey.Span) | MtpQuickAckTracker.TokenFlag;
        if (clientData.TransportState.QuickAck.TryAccept(token) != QuickAckAcceptResult.Accepted)
        {
            return;
        }

        var buf = ArrayPool<byte>.Shared.Rent(MtpMessageEncoder.MaxQuickAckLength);
        try
        {
            await clientData.SendLock.WaitAsync();
            try
            {
                var len = clientDataSender.EncodeQuickAck(clientData, token, buf);
                if (len > 0 && clientData.WebSocket.State == WebSocketState.Open)
                {
                    await clientData.WebSocket.SendAsync(buf.AsMemory(0, len),
                        WebSocketMessageType.Binary, true, CancellationToken.None);
                }
            }
            finally
            {
                clientData.SendLock.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private Task ProcessDataAsync(IMtpMessage mtpMessage,
        ClientData clientData)
    {
        if (clientData.IsFirstPacketParsed)
        {
            mtpMessage.ConnectionId = clientData.ConnectionId;
            mtpMessage.ClientIp = clientData.ClientIp;
            mtpMessage.DcId = clientData.DcId;
            mtpMessage.ConnectionType = clientData.ConnectionType;

            return messageDispatcher.DispatchAsync(mtpMessage);
        }

        return Task.CompletedTask;
    }

    private async Task ProcessWebSocketAsync(WebSocket webSocket,
        ClientData clientData)
    {
        var pipe = new Pipe();
        var writeTask = WritePipeAsync(webSocket, pipe.Writer);
        var readTask = ReadPipeAsync(pipe.Reader, clientData);
        var processResponseQueueTask = ProcessResponseQueueAsync(clientData);
        var processSendUnencryptedDataTask = ProcessSendUnencryptedDataAsync(clientData);

        try
        {
            // The receive side ends when the client disconnects or sends invalid data.
            await Task.WhenAll(writeTask, readTask);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "[ConnectionId: {ConnectionId}] WebSocket receive loop ended with an error",
                clientData.ConnectionId);
        }

        _isWebSocketConnected = false;
        clientManager.RemoveClient(clientData.ConnectionId);

        // Wake up the send loops; without this they would wait for new responses forever.
        clientData.EncryptedMessageResponseQueue.Writer.TryComplete();
        clientData.UnencryptedMessageResponseQueue.Writer.TryComplete();

        try
        {
            await Task.WhenAll(processSendUnencryptedDataTask, processResponseQueueTask);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "[ConnectionId: {ConnectionId}] WebSocket send loop ended with an error",
                clientData.ConnectionId);
        }

        messageQueueProcessor.Enqueue(new ClientDisconnectedEvent(clientData.ConnectionId, clientData.AuthKeyId, 0),
            clientData.AuthKeyId);
    }

    private async Task ProcessResponseQueueAsync(ClientData clientData)
    {
        var queue = clientData.EncryptedMessageResponseQueue;
        while (await queue.Reader.WaitToReadAsync() && _isWebSocketConnected)
        {
            while (queue.Reader.TryRead(out var response))
            {
                var encodedBytes =
                    ArrayPool<byte>.Shared.Rent(clientDataSender.GetEncodedDataMaxLength(response.Data.Length));
                try
                {
                    clientManager.UpdateAuthKeyId(clientData, response.AuthKeyId, clientData.ConnectionId);
                    await clientData.SendLock.WaitAsync();
                    try
                    {
                        var totalCount = clientDataSender.EncodeData(response, clientData, encodedBytes);
                        await clientData.WebSocket!.SendAsync(encodedBytes.AsMemory()[..totalCount],
                            WebSocketMessageType.Binary, true, default);
                    }
                    finally
                    {
                        clientData.SendLock.Release();
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(encodedBytes);
                    response.MemoryOwner?.Dispose();
                }
            }
        }
    }

    private async Task ReadPipeAsync(PipeReader reader,
        ClientData clientData)
    {
        try
        {
            while (_isWebSocketConnected)
            {
                var result = await reader.ReadAsync();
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
                            if (mtpMessage is EncryptedMessage { QuickAckRequested: true } encryptedMsg)
                            {
                                await SendQuickAckIfNeededAsync(clientData, encryptedMsg);
                            }

                            await ProcessDataAsync(mtpMessage, clientData);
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
        catch (MtpTransportException ex)
        {
            logger.LogWarning("[ConnectionId: {ConnectionId}] Closing WebSocket because of an MTProto transport error: {Message}",
                clientData.ConnectionId,
                ex.Message);
            // Stops WritePipeAsync (ReceiveAsync fails once the socket is aborted).
            clientData.WebSocket?.Abort();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[ConnectionId: {ConnectionId}] Failed to process WebSocket data, closing connection",
                clientData.ConnectionId);
            clientData.WebSocket?.Abort();
        }
        finally
        {
            await reader.CompleteAsync();
        }
    }

    private async Task WritePipeAsync(WebSocket webSocket,
        PipeWriter writer)
    {
        const int minimumBufferSize = 8192 * 2;
        try
        {
            while (webSocket.State == WebSocketState.Open)
            {
                var memory = writer.GetMemory(minimumBufferSize);
                var receiveResult = await webSocket.ReceiveAsync(memory, CancellationToken.None);
                if (receiveResult.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (receiveResult.MessageType == WebSocketMessageType.Binary)
                {
                    writer.Advance(receiveResult.Count);
                    var flushResult = await writer.FlushAsync();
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
            // The socket was aborted.
        }
        finally
        {
            await writer.CompleteAsync();
            _isWebSocketConnected = false;
        }
    }
}
