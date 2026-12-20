using System.Buffers.Binary;
using System.Net.Sockets;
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
    private static readonly TimeSpan FirstPacketTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan HalfCloseDrainTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan WorkerStopTimeout = TimeSpan.FromSeconds(5);
    private const int OutboundFlushBatchThresholdBytes = 64 * 1024;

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

            var processSendOutboundTask = ProcessSendOutboundAsync(clientData, connection, cancellationToken);
            var processReceiveDataTask = ProcessReceiveDataAsync(clientData, connection, mtProxySecret, cancellationToken);

            var tasks = new Task[]
            {
                processSendOutboundTask,
                processReceiveDataTask
            };

            // If any worker exits, stop the other workers.
            Task? completedTask = null;
            try
            {
                completedTask = await Task.WhenAny(tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Both workers may still be blocked in transport operations.
            }

            if (completedTask == processReceiveDataTask &&
                processReceiveDataTask.IsCompletedSuccessfully &&
                processReceiveDataTask.Result)
            {
                // The client closed its sending side (half-close): give the responses already queued a short
                // time to be written before the connection is torn down.
                await Task.WhenAny(processSendOutboundTask, Task.Delay(HalfCloseDrainTimeout, cancellationToken))
                    .ConfigureAwait(false);
            }

            // Stop the remaining workers deterministically (for example after a transport error the
            // send loop would otherwise wait until Kestrel reports the connection as closed).
            await cts.CancelAsync().ConfigureAwait(false);

            // Wake pending transport operations even if the pipe hasn't observed token cancellation.
            if (!processReceiveDataTask.IsCompleted)
            {
                connection.Transport.Input.CancelPendingRead();
            }
            if (!processSendOutboundTask.IsCompleted || !processReceiveDataTask.IsCompleted)
            {
                connection.Transport.Output.CancelPendingFlush();
            }

            var stopped = StopConnectionAsync(connection, clientData, tasks);
            try
            {
                await stopped.WaitAsync(WorkerStopTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The timeout and successful shutdown can race under scheduler load.
                if (stopped.IsCompletedSuccessfully)
                {
                    return;
                }

                // Leave pipe and queue cleanup to StopConnectionAsync after the workers exit.
                connection.Abort();
                logger.ConnectionWorkerFailed(new TimeoutException(
                    $"Connection workers did not stop in time. Send: {processSendOutboundTask.Status}, " +
                    $"receive: {processReceiveDataTask.Status}."), clientData.ConnectionId);
            }
        }
        finally
        {
            await connectionClosedRegistration.DisposeAsync();
            // Ensure deterministic cleanup even if Kestrel fires ConnectionClosed after registration disposal.
            OnConnectionClosed(connection, clientData, connectionTypeFeature, remoteEndPoint);
        }
    }

    private void OnConnectionClosed(
        ConnectionContext connection,
        ClientData clientData,
        ConnectionTypeFeature? connectionTypeFeature,
        EndPoint? remoteEndPoint)
    {
        if (!clientManager.TryRemoveClient(connection.ConnectionId, out _))
        {
            return;
        }

        // Connections that never sent an encrypted message are unknown to the session server and are not reported.
        foreach (var authKeyId in clientData.GetAuthKeyIdsToNotifyOnClose())
        {
            messageQueueProcessor.Enqueue(
                new ClientDisconnectedEvent(clientData.ConnectionId, authKeyId, 0),
                authKeyId);
        }

        var pendingQuickAckCount = clientData.TransportState.QuickAck.Reset();
        if (pendingQuickAckCount > 0)
        {
            logger.PendingQuickAcksDiscarded(connection.ConnectionId, pendingQuickAckCount);
        }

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
        // The workers are cancelled already. The pipes are completed only after they stopped: a PipeReader/PipeWriter
        // must not be completed while another thread is still reading from or writing to it.
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected when the connection is closed.
        }
        catch (IOException)
        {
            // Expected when the TCP connection is closed.
        }
        catch (ObjectDisposedException)
        {
            // Expected when the transport is already disposed.
        }
        catch (Exception ex)
        {
            logger.ConnectionWorkerFailed(ex, clientData.ConnectionId);
        }
        finally
        {
            await CompletePipesAsync(connection).ConfigureAwait(false);
            clientData.CompleteAndDrainOutboundQueue();
        }
    }

    private static async Task CompletePipesAsync(ConnectionContext connection)
    {
        try
        {
            await connection.Transport.Input.CompleteAsync().ConfigureAwait(false);
        }
        catch
        {
            // The transport may already be completed.
        }

        try
        {
            await connection.Transport.Output.CompleteAsync().ConfigureAwait(false);
        }
        catch
        {
            // The transport may already be completed.
        }
    }

    /// <returns>true when the client closed its sending side.</returns>
    private async Task<bool> ProcessReceiveDataAsync(
        ClientData clientData,
        ConnectionContext connection,
        MtProxySecret? mtProxySecret,
        CancellationToken cancellationToken)
    {
        var input = connection.Transport.Input;
        var firstPacketDeadlineTicks = Environment.TickCount64 + (long)FirstPacketTimeout.TotalMilliseconds;
        var peerCompleted = false;
        var fakeTlsPending = new ArrayBufferWriter<byte>();
        var maxClockSkewSeconds = gatewayOptions.Value.MtProxy?.MaxClockSkewSeconds ?? 300;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                ReadResult result;

                try
                {
                    if (!clientData.IsFirstPacketParsed)
                    {
                        var remainingMs = firstPacketDeadlineTicks - Environment.TickCount64;
                        if (remainingMs <= 0)
                        {
                            break;
                        }

                        using var handshakeTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        handshakeTimeoutCts.CancelAfter(TimeSpan.FromMilliseconds(remainingMs));
                        result = await input.ReadAsync(handshakeTimeoutCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        result = await input.ReadAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException ex) when (IsExpectedDisconnect(ex))
                {
                    logger.ConnectionResetByPeer(clientData.ConnectionId, ex.Message);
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
                            peerCompleted = true;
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
                                        peerCompleted = true;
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

                                // No MTProto frames have been dispatched yet, so OutboundQueue is empty and
                                // writing ServerHello directly before parsing cannot interleave with outbound frames.
                                await SendRawAsync(serverResponse, connection, cancellationToken).ConfigureAwait(false);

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

                    await DispatchMessagesAsync(parsedMessages, clientData, cancellationToken)
                        .ConfigureAwait(false);

                    if (result.IsCompleted)
                    {
                        if (!buffer.IsEmpty)
                        {
                            logger.ConnectionClosedWithUnprocessedBytes(clientData.ConnectionId, buffer.Length);
                        }

                        peerCompleted = true;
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
            // The byte stream cannot be resynchronized: close the connection.
            logger.ConnectionClosedOnTransportError(clientData.ConnectionId, ex.Message);
        }
        catch (ConnectionResetException ex)
        {
            logger.ConnectionResetByPeer(clientData.ConnectionId, ex.Message);
        }
        catch (ConnectionAbortedException ex)
        {
            logger.ConnectionResetByPeer(clientData.ConnectionId, ex.Message);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (IOException ex)
            when (cancellationToken.IsCancellationRequested || IsExpectedDisconnect(ex))
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                logger.ConnectionResetByPeer(clientData.ConnectionId, ex.Message);
            }
        }
        catch (ObjectDisposedException)
            when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.ReceivedDataProcessingFailed(ex, clientData.ConnectionId);
        }
        finally
        {
            try
            {
                await input.CompleteAsync().ConfigureAwait(false);
            }
            catch
            {
                // The transport may already be completed.
            }
        }

        return peerCompleted;
    }

    private void ParseFrames(
        ref ReadOnlySequence<byte> buffer,
        ClientData clientData,
        byte[]? mtProxySecret,
        List<IMtpMessage> parsedMessages)
    {
        if (!clientData.IsFirstPacketParsed)
        {
            // Waits (consumes nothing) until enough bytes are received to detect the transport.
            var secretSpan = mtProxySecret is { Length: > 0 } ? mtProxySecret.AsSpan() : ReadOnlySpan<byte>.Empty;
            messageParser.ProcessFirstUnencryptedPacket(ref buffer, clientData, secretSpan);
        }

        // A single read may contain several frames (sticky packets) or only a part of one;
        // the parser returns false and leaves the remaining bytes in the pipe until more data arrives.
        while (messageParser.TryParse(ref buffer, clientData, out var mtpMessage))
        {
            parsedMessages.Add(mtpMessage);
        }
    }

    private async Task DispatchMessagesAsync(
        List<IMtpMessage> parsedMessages,
        ClientData clientData,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < parsedMessages.Count; i++)
        {
            try
            {
                await ProcessDataAsync(parsedMessages[i], clientData, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                for (var j = i; j < parsedMessages.Count; j++)
                {
                    parsedMessages[j].MemoryOwner?.Dispose();
                }

                throw;
            }
            catch
            {
                for (var j = i + 1; j < parsedMessages.Count; j++)
                {
                    parsedMessages[j].MemoryOwner?.Dispose();
                }

                throw;
            }
        }
    }

    private async Task ProcessSendOutboundAsync(
        ClientData clientData,
        ConnectionContext connection,
        CancellationToken cancellationToken)
    {
        var queue = clientData.OutboundQueue;
        var output = connection.Transport.Output;

        try
        {
            while (await queue.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var pendingBytes = 0;

                while (!cancellationToken.IsCancellationRequested && queue.Reader.TryRead(out var item))
                {
                    clientData.ReleaseOutboundBytes(item.ByteLength);
                    try
                    {
                        pendingBytes += WriteOutboundItemToPipe(item, clientData, output);
                    }
                    finally
                    {
                        item.DisposeMemoryOwner();
                    }

                    if (pendingBytes >= OutboundFlushBatchThresholdBytes)
                    {
                        var flushResult = await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                        pendingBytes = 0;
                        if (flushResult.IsCanceled || flushResult.IsCompleted)
                        {
                            return;
                        }
                    }
                }

                if (pendingBytes > 0)
                {
                    var flushResult = await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                    if (flushResult.IsCanceled || flushResult.IsCompleted)
                    {
                        return;
                    }
                }
            }
        }
        catch (ConnectionResetException)
        {
        }
        catch (ConnectionAbortedException)
        {
        }
        catch (SocketException ex) when (IsExpectedDisconnect(ex))
        {
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (IOException ex)
            when (cancellationToken.IsCancellationRequested || IsExpectedDisconnect(ex))
        {
        }
        catch (ObjectDisposedException)
            when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private static bool IsExpectedDisconnect(Exception ex)
    {
        return (ex is IOException ? ex.InnerException : ex) is SocketException
        {
            SocketErrorCode: SocketError.ConnectionReset
                or SocketError.ConnectionAborted
                or SocketError.TimedOut
                or SocketError.Shutdown
                or SocketError.OperationAborted
        };
    }

    private int WriteOutboundItemToPipe(
        in OutboundMessageItem item,
        ClientData clientData,
        PipeWriter output)
    {
        switch (item.Kind)
        {
            case OutboundMessageKind.Encrypted:
            {
                var response = item.Encrypted!;
                clientManager.UpdateAuthKeyId(clientData, response.AuthKeyId, clientData.ConnectionId);
                var maxLength = clientDataSender.GetEncodedDataMaxLength(response.Data.Length);
                if (!clientData.FakeTlsEnabled)
                {
                    var memory = output.GetMemory(maxLength);
                    var totalCount = clientDataSender.EncodeData(response, clientData, memory);
                    output.Advance(totalCount);
                    return totalCount;
                }

                var rented = ArrayPool<byte>.Shared.Rent(maxLength);
                try
                {
                    var totalCount = clientDataSender.EncodeData(response, clientData, rented);
                    FakeTlsHandshake.WrapTlsApplicationData(rented.AsSpan(0, totalCount), output);
                    return ComputeWrappedTlsLength(totalCount);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
            case OutboundMessageKind.Unencrypted:
            {
                var response = item.Unencrypted!;
                var maxLength = clientDataSender.GetEncodedDataMaxLength(response.Data.Length);
                if (!clientData.FakeTlsEnabled)
                {
                    var memory = output.GetMemory(maxLength);
                    var totalCount = clientDataSender.EncodeData(response, clientData, memory);
                    output.Advance(totalCount);
                    return totalCount;
                }

                var rented = ArrayPool<byte>.Shared.Rent(maxLength);
                try
                {
                    var totalCount = clientDataSender.EncodeData(response, clientData, rented);
                    FakeTlsHandshake.WrapTlsApplicationData(rented.AsSpan(0, totalCount), output);
                    return ComputeWrappedTlsLength(totalCount);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
            case OutboundMessageKind.QuickAck:
            {
                if (!clientData.FakeTlsEnabled)
                {
                    var memory = output.GetMemory(MtpMessageEncoder.MaxQuickAckLength);
                    var totalCount = clientDataSender.EncodeQuickAck(clientData, item.QuickAckToken, memory.Span);
                    if (totalCount > 0)
                    {
                        output.Advance(totalCount);
                        logger.QuickAckSent(clientData.ConnectionId, item.QuickAckToken);
                    }

                    return totalCount;
                }

                Span<byte> quickAckBuf = stackalloc byte[MtpMessageEncoder.MaxQuickAckLength];
                var quickAckCount = clientDataSender.EncodeQuickAck(clientData, item.QuickAckToken, quickAckBuf);
                if (quickAckCount > 0)
                {
                    FakeTlsHandshake.WrapTlsApplicationData(quickAckBuf[..quickAckCount], output);
                    logger.QuickAckSent(clientData.ConnectionId, item.QuickAckToken);
                    return ComputeWrappedTlsLength(quickAckCount);
                }

                return 0;
            }
            default:
                return 0;
        }
    }

    private static int ComputeWrappedTlsLength(int plaintextLength)
    {
        if (plaintextLength <= 0)
        {
            return 0;
        }

        var recordCount = (plaintextLength + FakeTlsHandshake.MaxTlsRecordPayload - 1) / FakeTlsHandshake.MaxTlsRecordPayload;
        return plaintextLength + recordCount * FakeTlsHandshake.TlsRecordHeaderLength;
    }

    private static async Task SendRawAsync(
        ReadOnlyMemory<byte> data,
        ConnectionContext connection,
        CancellationToken cancellationToken)
    {
        await connection.Transport.Output.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        await connection.Transport.Output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task ProcessDataAsync(
        IMtpMessage mtpMessage,
        ClientData clientData,
        CancellationToken cancellationToken)
    {
        mtpMessage.ConnectionType = clientData.ConnectionType;
        mtpMessage.DcId = clientData.DcId;

        if (mtpMessage is EncryptedMessage encryptedMessage)
        {
            if (!clientData.TryTrackInboundAuthKeyId(encryptedMessage.AuthKeyId))
            {
                encryptedMessage.MemoryOwner?.Dispose();
                throw new MtpTransportException("Too many distinct auth key IDs on a single connection.");
            }

            if (encryptedMessage.QuickAckRequested &&
                !clientData.TransportState.QuickAck.OnRequested())
            {
                // Too many unanswered requests: process the payload but do not acknowledge it.
                encryptedMessage.QuickAckRequested = false;
                logger.TooManyPendingQuickAcks(clientData.ConnectionId);
            }
        }

        if (clientData.IsFirstPacketParsed)
        {
            mtpMessage.ConnectionId = clientData.ConnectionId;
            mtpMessage.ClientIp = clientData.ClientIp;
            return messageDispatcher.DispatchAsync(mtpMessage, cancellationToken);
        }

        return Task.CompletedTask;
    }
}
