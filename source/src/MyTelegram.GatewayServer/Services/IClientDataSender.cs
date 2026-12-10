namespace MyTelegram.GatewayServer.Services;

public interface IClientDataSender
{
    Task SendAsync(ReadOnlyMemory<byte> data,
        ClientData clientData);

    Task SendAsync(UnencryptedMessageResponse data);
    Task SendAsync(EncryptedMessageResponse data);
    Task SendAsync(QuickAckEvent data);
    int EncodeData(EncryptedMessageResponse data, ClientData d, Memory<byte> encodedBytes);
    int EncodeData(UnencryptedMessageResponse data, ClientData d, Memory<byte> encodedBytes);
    int EncodeQuickAck(ClientData d, uint quickAckToken, Span<byte> encodedBytes);
    int GetEncodedDataMaxLength(int messageDataLength);
}
