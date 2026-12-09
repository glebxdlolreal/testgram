using System.Buffers.Binary;
using Microsoft.Extensions.Options;
using MyTelegram.GatewayServer.Configurations;

namespace MyTelegram.GatewayServer.Services;

public sealed class MtpConnectionHandler(
    IClientManager clientManager,
    IMtpMessageParser messageParser,
    IMtpMessageDispatcher messageDispatcher,
    ILogger<MtpConnectionHandler> logger,
    IClientDataSender clientDataSender,
    IHostApplicationLifetime applicationLifetime,
    IMessageQueueProcessor<ClientDisconnectedEvent> messageQueueProcessor,
    IOptions<MyTelegramGatewayServerOption> gatewayOptions)
    : ConnectionHandler
{
    public override async Task OnConnectedAsync(ConnectionContext connection)
    {
        var remoteEndPoint = connection.RemoteEndPoint;
        var proxyProtocolFeature = connection.Features.Get<ProxyProtocolFeature>();
        var connectionTypeFeature = connection.Features.Get<ConnectionTypeFeature>();

        var remoteAddress = (connection.RemoteEndPoint as IPEndPoint)?.Address;
        // Map IPv4-mapped IPv6 (::ffff:1.2.3.4) back to plain IPv4 so saved session
        // metadata doesn't surface the ::ffff: prefix in clients.
        if (remoteAddress != null && remoteAddress.IsIPv4MappedToIPv6)
        {
            remoteAddress = remoteAddress.MapToIPv4();
        }
        var clientIp = remoteAddress?.ToString() ?? string.Empty;
        if (proxyProtocolFeature != null)
        {
            var sourceIp = proxyProtocolFeature.SourceIp;
            if (sourceIp.IsIPv4MappedToIPv6)
            {
                sourceIp = sourceIp.MapToIPv4();
            }
            remoteEndPoint = new IPEndPoint(sourceIp, proxyProtocolFeature.SourcePort);
            clientIp = sourceIp.ToString();

            logger.NewClientConnectedWUsingProxyProtocolV2(
                connection.ConnectionId,
                connectionTypeFeature?.DcId,
                (connection.LocalEndPoint as IPEndPoint)?.Port,
                connectionTypeFeature?.ConnectionType,
                remoteEndPoint,
                connection.RemoteEndPoint,
                clientManager.GetOnlineCount());
        }
        else
        {
            logger.NewClientConnected(
                connection.ConnectionId,
                connectionTypeFeature?.DcId,
                (connection.LocalEndPoint as IPEndPoint)?.Port,
                connectionTypeFeature?.ConnectionType,
                remoteEndPoint,
                clientManager.GetOnlineCount());
        }

        MtProxySecret? mtProxySecret = null;
        if (gatewayOptions.Value.MtProxy?.Enabled != false)
        {
            MtProxySecret.TryParse(gatewayOptions.Value.ResolveMtProxySecret(), out mtProxySecret);
        }

        var clientData = new ClientData
        {
            ConnectionContext = connection,
            ConnectionId = connection.ConnectionId,
            ClientType = ClientType.Tcp,
            ClientIp = clientIp,
            ConnectionType = connectionTypeFeature?.ConnectionType ?? ConnectionType.Generic,
            DcId = connectionTypeFeature?.DcId ?? 0,
            MtProxySecret16 = mtProxySecret?.RawSecret16
        };

        clientManager.AddClient(connection.ConnectionId, clientData);

        var connectionClosedRegistration = connection.ConnectionClosed.Register(() =>
        {
            OnConnectionClosed(connection, clientData, connectionTypeFeature, remoteEndPoint);
        });

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(
                connection.ConnectionClosed,
                applicationLifetime.ApplicationStopping);

            var cancellationToken = cts.Token;

            var processSendUnencryptedDataTask = ProcessSendUnencryptedDataAsync(clientData, connection, cancellationToken);
            var processSendDataTask = ProcessSendDataAsync(clientData, connection, cancellationToken);
            var processReceiveDataTask = ProcessReceiveDataAsync(clientData, connection, mtProxySecret, cancellationToken);

            var tasks = new[]
            {
                processSendUnencryptedDataTask,
                processSendDataTask,
                processReceiveDataTask
            };

            // If any worker exits, stop the other workers.
            await Task.WhenAny(tasks).ConfigureAwait(false);

            // Stop the remaining workers deterministically (for example after a transport error the
            // send loops would otherwise wait until Kestrel reports the connection as closed).
            await cts.CancelAsync().ConfigureAwait(false);

            await StopConnectionAsync(connection, clientData, tasks).ConfigureAwait(false);
        }
        finally
        {
            await connectionClosedRegistration.DisposeAsync();
        }
    }

    private void OnConnectionClosed(
        ConnectionContext connection,
        ClientData clientData,
        ConnectionTypeFeature? connectionTypeFeature,
        EndPoint? remoteEndPoint)
    {
        if (clientManager.TryRemoveClient(connection.ConnectionId, out _))
        {
            messageQueueProcessor.Enqueue(
                new ClientDisconnectedEvent(clientData.ConnectionId, clientData.AuthKeyId, 0),
                clientData.AuthKeyId);
        }

        clientData.UnencryptedMessageResponseQueue.Writer.TryComplete();
        clientData.EncryptedMessageResponseQueue.Writer.TryComplete();

        logger.ClientDisconnected(
            connection.ConnectionId,
            connectionTypeFeature?.DcId,
            remoteEndPoint,
            clientData.AuthKeyId);
    }

    private async Task StopConnectionAsync(
        ConnectionContext connection,
        ClientData clientData,
        Task[] tasks)
    {
        try
        {
            connection.Transport.Input.CancelPendingRead();
        }
        catch
        {
        }

        try
        {
            connection.Transport.Output.CancelPendingFlush();
        }
        catch
        {
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "[ConnectionId: {ConnectionId}] Connection worker failed",
                clientData.ConnectionId);
        }

        try
        {
            await connection.Transport.Input.CompleteAsync().ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            await connection.Transport.Output.CompleteAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task ProcessReceiveDataAsync(
        ClientData clientData,
        ConnectionContext connection,
        MtProxySecret? mtProxySecret,
        CancellationToken cancellationToken)
    {
        var input = connection.Transport.Input;
        var fakeTlsPending = new ArrayBufferWriter<byte>();
        var maxClockSkewSeconds = gatewayOptions.Value.MtProxy?.MaxClockSkewSeconds ?? 300;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                ReadResult result;

                try
                {
                    result = await input.ReadAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                    when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                var buffer = result.Buffer;

                try
                {
                    if (result.IsCanceled)
                    {
                        break;
                    }

                    if (buffer.Length == 0)
                    {
                        if (result.IsCompleted)
                        {
                            break;
                        }

                        continue;
                    }

                    if (!clientManager.TryGetClientData(connection.ConnectionId, out _))
                    {
                        break;
                    }

                    // 1. Optional MTProxy FakeTLS ClientHello handshake (0x16 0x03 0x01) when 0xee secret is configured.
                    if (!clientData.IsFirstPacketParsed && !clientData.FakeTlsHandshakeCompleted
                        && mtProxySecret is { IsFakeTls: true } && buffer.Length >= 3)
                    {
                        byte[] prefix3 = new byte[3];
                        buffer.Slice(0, 3).CopyTo(prefix3);
                        if (FakeTlsHandshake.IsTlsClientHelloPrefix(prefix3))
                        {
                            var helloLen = (int)Math.Min(buffer.Length, 4096);
                            var helloBuf = ArrayPool<byte>.Shared.Rent(helloLen);
                            try
                            {
                                buffer.Slice(0, helloLen).CopyTo(helloBuf);
                                var ok = FakeTlsHandshake.TryHandleClientHello(
                                    helloBuf.AsSpan(0, helloLen),
                                    mtProxySecret.RawSecret16,
                                    DateTimeOffset.UtcNow,
                                    maxClockSkewSeconds,
                                    out var consumedBytes,
                                    out var serverResponse,
                                    out var needMoreData,
                                    out var error);

                                if (needMoreData)
                                {
                                    if (result.IsCompleted)
                                    {
                                        break;
                                    }

                                    continue;
                                }

                                if (!ok || serverResponse == null)
                                {
                                    throw new MtpTransportException(error ?? "FakeTLS ClientHello verification failed");
                                }

                                buffer = buffer.Slice(consumedBytes);
                                clientData.FakeTlsEnabled = true;
                                clientData.FakeTlsHandshakeCompleted = true;

                                await clientData.SendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                                try
                                {
                                    await SendRawAsync(serverResponse, connection, cancellationToken).ConfigureAwait(false);
                                }
                                finally
                                {
                                    clientData.SendLock.Release();
                                }

                                logger.LogInformation("[ConnectionId: {ConnectionId}] MTProxy FakeTLS handshake completed",
                                    clientData.ConnectionId);
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(helloBuf);
                            }
                        }
                    }

                    var parsedMessages = new List<IMtpMessage>();
                    if (clientData.FakeTlsEnabled)
                    {
                        // Unwrap TLS ApplicationData records into fakeTlsPending and feed MTProto parser.
                        FakeTlsHandshake.UnwrapTlsRecords(ref buffer, fakeTlsPending);
                        if (fakeTlsPending.WrittenCount > 0)
                        {
                            var mtpSeq = new ReadOnlySequence<byte>(fakeTlsPending.WrittenMemory);
                            ParseFrames(ref mtpSeq, clientData, clientData.MtProxySecret16, parsedMessages);

                            // Compact remaining unparsed bytes in fakeTlsPending.
                            if (mtpSeq.IsEmpty)
                            {
                                fakeTlsPending.Clear();
                            }
                            else if (mtpSeq.Length < fakeTlsPending.WrittenCount)
                            {
                                var remaining = mtpSeq.ToArray();
                                fakeTlsPending.Clear();
                                fakeTlsPending.Write(remaining);
                            }
                        }
                    }
                    else
                    {
                        ParseFrames(ref buffer, clientData, clientData.MtProxySecret16, parsedMessages);
                    }

                    await DispatchMessagesAsync(parsedMessages, clientData, connection, cancellationToken)
                        .ConfigureAwait(false);

                    if (result.IsCompleted)
                    {
                        if (!buffer.IsEmpty)
                        {
                            logger.LogDebug(
                                "[ConnectionId: {ConnectionId}] Connection closed by the client with {Count} unprocessed byte(s)",
                                clientData.ConnectionId,
                                buffer.Length);
                        }

                        break;
                    }
                }
                finally
                {
                    input.AdvanceTo(buffer.Start, buffer.End);
                }
            }
        }
        catch (MtpTransportException ex)
        {
            logger.LogWarning(
                "[ConnectionId: {ConnectionId}] Closing connection because of an MTProto transport error: {Message}",
                clientData.ConnectionId,
                ex.Message);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (IOException)
            when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
            when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "[ConnectionId: {ConnectionId}] Failed to process received data, closing connection",
                clientData.ConnectionId);
        }
        finally
        {
            try
            {
                await input.CompleteAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private void ParseFrames(
        ref ReadOnlySequence<byte> buffer,
        ClientData clientData,
        byte[]? mtProxySecret,
        List<IMtpMessage> parsedMessages)
    {
        if (!clientData.IsFirstPacketParsed)
        {
            var secretSpan = mtProxySecret is { Length: > 0 } ? mtProxySecret.AsSpan() : ReadOnlySpan<byte>.Empty;
            messageParser.ProcessFirstUnencryptedPacket(ref buffer, clientData, secretSpan);
        }

        while (messageParser.TryParse(ref buffer, clientData, out var mtpMessage))
        {
            parsedMessages.Add(mtpMessage);
        }
    }

    private async Task DispatchMessagesAsync(
        List<IMtpMessage> parsedMessages,
        ClientData clientData,
        ConnectionContext connection,
        CancellationToken cancellationToken)
    {
        foreach (var mtpMessage in parsedMessages)
        {
            if (mtpMessage is EncryptedMessage { QuickAckRequested: true } encryptedMsg)
            {
                await SendQuickAckIfNeededAsync(clientData, encryptedMsg, connection, cancellationToken)
                    .ConfigureAwait(false);
            }

            await ProcessDataAsync(mtpMessage, clientData).ConfigureAwait(false);
        }
    }

    private async Task SendQuickAckIfNeededAsync(
        ClientData clientData,
        EncryptedMessage encryptedMessage,
        ConnectionContext connection,
        CancellationToken cancellationToken)
    {
        if (encryptedMessage.MsgKey.Length < 4)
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
            await clientData.SendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var len = clientDataSender.EncodeQuickAck(clientData, token, buf);
                if (len > 0)
                {
                    await SendFramedAsync(buf.AsMemory(0, len), clientData, connection, cancellationToken)
                        .ConfigureAwait(false);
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

    private async Task ProcessSendUnencryptedDataAsync(
        ClientData clientData,
        ConnectionContext connection,
        CancellationToken cancellationToken)
    {
        var queue = clientData.UnencryptedMessageResponseQueue;

        try
        {
            while (await queue.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (queue.Reader.TryRead(out var response))
                {
                    try
                    {
                        if (!clientManager.TryGetClientData(clientData.ConnectionId, out var currentClientData))
                        {
                            logger.CachedClientInfoNotFound(clientData.ConnectionId);
                            continue;
                        }

                        var maxLength = clientDataSender.GetEncodedDataMaxLength(response.Data.Length);
                        var encodedBytes = ArrayPool<byte>.Shared.Rent(maxLength);

                        try
                        {
                            await clientData.SendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                            try
                            {
                                var totalCount = clientDataSender.EncodeData(response, currentClientData, encodedBytes);
                                await SendFramedAsync(encodedBytes.AsMemory(0, totalCount), clientData, connection, cancellationToken)
                                    .ConfigureAwait(false);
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
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (IOException)
            when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
            when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task ProcessSendDataAsync(
        ClientData clientData,
        ConnectionContext connection,
        CancellationToken cancellationToken)
    {
        var queue = clientData.EncryptedMessageResponseQueue;

        try
        {
            while (await queue.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (queue.Reader.TryRead(out var response))
                {
                    try
                    {
                        using var memoryOwner = MemoryPool<byte>.Shared.Rent(
                            clientDataSender.GetEncodedDataMaxLength(response.Data.Length));
                        var encodedBytes = memoryOwner.Memory;

                        clientManager.UpdateAuthKeyId(clientData, response.AuthKeyId, clientData.ConnectionId);

                        await clientData.SendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                        try
                        {
                            var totalCount = clientDataSender.EncodeData(response, clientData, encodedBytes);
                            await SendFramedAsync(encodedBytes[..totalCount], clientData, connection, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            clientData.SendLock.Release();
                        }
                    }
                    finally
                    {
                        response.MemoryOwner?.Dispose();
                    }
                }
            }
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (IOException)
            when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
            when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private static async Task SendFramedAsync(
        ReadOnlyMemory<byte> data,
        ClientData clientData,
        ConnectionContext connection,
        CancellationToken cancellationToken)
    {
        if (clientData.FakeTlsEnabled)
        {
            var tlsWriter = new ArrayBufferWriter<byte>(data.Length + FakeTlsHandshake.TlsRecordHeaderLength * 2);
            FakeTlsHandshake.WrapTlsApplicationData(data.Span, tlsWriter);
            await SendRawAsync(tlsWriter.WrittenMemory, connection, cancellationToken).ConfigureAwait(false);
            return;
        }

        await SendRawAsync(data, connection, cancellationToken).ConfigureAwait(false);
    }

    private static async Task SendRawAsync(
        ReadOnlyMemory<byte> data,
        ConnectionContext connection,
        CancellationToken cancellationToken)
    {
        await connection.Transport.Output.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        await connection.Transport.Output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task ProcessDataAsync(IMtpMessage mtpMessage, ClientData clientData)
    {
        mtpMessage.ConnectionType = clientData.ConnectionType;
        mtpMessage.DcId = clientData.DcId;

        if (clientData.IsFirstPacketParsed)
        {
            mtpMessage.ConnectionId = clientData.ConnectionId;
            mtpMessage.ClientIp = clientData.ClientIp;
            return messageDispatcher.DispatchAsync(mtpMessage);
        }

        return Task.CompletedTask;
    }
}
