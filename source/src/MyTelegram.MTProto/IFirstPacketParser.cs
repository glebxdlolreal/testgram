namespace MyTelegram.MTProto;

public interface IFirstPacketParser
{
    FirstPacketData Parse(ReadOnlySpan<byte> firstPacket);

    FirstPacketData Parse(ReadOnlySpan<byte> firstPacket, ReadOnlySpan<byte> mtProxySecret)
        => Parse(firstPacket);
}
