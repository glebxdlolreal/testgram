namespace MyTelegram.MTProto;

public interface IMtpMessageParser
{
    void ProcessFirstUnencryptedPacket(ref ReadOnlySequence<byte> data,
        IClientData d);

    void ProcessFirstUnencryptedPacket(ref ReadOnlySequence<byte> data,
        IClientData d,
        ReadOnlySpan<byte> mtProxySecret)
        => ProcessFirstUnencryptedPacket(ref data, d);

    bool TryParse(ref ReadOnlySequence<byte> data,
        IClientData clientData,
        [NotNullWhen(true)] out IMtpMessage? message);
}
