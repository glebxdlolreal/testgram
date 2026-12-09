namespace MyTelegram.GatewayServer.Services;

public class ClientDataSender(
    IClientManager clientManager,
    ILogger<ClientDataSender> logger,
    IMessageQueueProcessor<ClientDisconnectedEvent> messageQueueProcessor,
    IMtpMessageEncoder messageEncoder,
    IMtProtoHttpSessionStore? httpSessionStore = null)
    : IClientDataSender, ITransientDependency
{
    public Task SendAsync(UnencryptedMessageResponse data)
    {
        if (!clientManager.TryGetClientData(data.ConnectionId, out var d))
        {
            logger.CachedClientInfoNotFound(data.ConnectionId);
            return Task.CompletedTask;
        }

        // TryWrite never blocks on an unbounded channel and does not create a faulted task when the
        // channel has been completed because the connection is closing.
        d.UnencryptedMessageResponseQueue?.Writer.TryWrite(data);

        return Task.CompletedTask;
    }

    public Task SendAsync(EncryptedMessageResponse data)
    {
        if (!clientManager.TryGetClientData(data.ConnectionId, out var d))
        {
            if (!clientManager.TryGetClientData(data.AuthKeyId, out d))
            {
                if (httpSessionStore != null && data.AuthKeyId != 0 && httpSessionStore.TryEnqueue(data.AuthKeyId, data))
                {
                    return Task.CompletedTask;
                }

                logger.CachedClientInfoNotFound2(data.ConnectionId, data.AuthKeyId);
                messageQueueProcessor.Enqueue(new ClientDisconnectedEvent(data.ConnectionId, data.AuthKeyId, 0), 0);
                return Task.CompletedTask;
            }
        }

        d?.EncryptedMessageResponseQueue.Writer.TryWrite(data);

        return Task.CompletedTask;
    }

    public int EncodeData(EncryptedMessageResponse data, ClientData d, Memory<byte> encodedBytes)
    {
        return messageEncoder.Encode(d, data, encodedBytes.Span);
    }

    public int EncodeData(UnencryptedMessageResponse data, ClientData d, Memory<byte> encodedBytes)
    {
        return messageEncoder.Encode(d, data, encodedBytes.Span);
    }

    public int EncodeQuickAck(ClientData d, uint quickAckToken, Span<byte> encodedBytes)
    {
        return messageEncoder.EncodeQuickAck(d, quickAckToken, encodedBytes);
    }

    public async Task SendAsync(ReadOnlyMemory<byte> encodedBytes,
        ClientData clientData)
    {
        switch (clientData.ClientType)
        {
            case ClientType.Tcp:
                await clientData.ConnectionContext!.Transport.Output.WriteAsync(encodedBytes);
                await clientData.ConnectionContext!.Transport.Output.FlushAsync();
                break;

            case ClientType.WebSocket:
                await clientData.WebSocket!.SendAsync(encodedBytes, WebSocketMessageType.Binary, true, default);
                break;
        }
    }

    public int GetEncodedDataMaxLength(int messageDataLength)
    {
        // Transport overhead: Abridged 1/4 | Intermediate 4 | Padded intermediate 4 + (0~15) | Full 12
        // plus the unencrypted header: authKeyId(8), messageId(8), messageDataLength(4), messageData
        return MtpMessageEncoder.MaxTransportOverhead + 8 + 8 + 4 + messageDataLength;
    }
}
