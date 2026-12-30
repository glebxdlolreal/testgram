using System.Security.Cryptography;

namespace MyTelegram.MTProto;

/// <summary>
/// Detects the MTProto transport from the first bytes of a TCP/WebSocket connection.
/// Supports Abridged, Intermediate, Padded Intermediate, Full (both plain and obfuscated2),
/// MTProxy secret-derived obfuscation, and FakeTLS ClientHello detection (<c>0x160301</c>).
/// https://corefork.telegram.org/mtproto/mtproto-transports
/// </summary>
public class FirstPacketParser(
    ILogger<FirstPacketParser> logger,
    IAesHelper aesHelper)
    : IFirstPacketParser, ITransientDependency
{
    public const int ConnectionPrefixBytes = 64;

    private const byte AbridgedFlag = 0xef;
    private const uint AbridgedTag = 0xefefefef;
    private const uint IntermediateTag = 0xeeeeeeee;
    private const uint PaddedIntermediateTag = 0xdddddddd;
    private const uint FullTag = 0x00000000;

    // Identifiers that tdlib refuses to generate as the first int of an obfuscation header,
    // because the server uses them to recognize other protocols (HTTP methods and TLS).
    private const uint HttpHead = 0x44414548; // "HEAD"
    private const uint HttpPost = 0x54534f50; // "POST"
    private const uint HttpGet = 0x20544547; // "GET "
    private const uint HttpOptions = 0x4954504f; // "OPTI"
    private const uint TlsClientHello = 0x02010316;

    public FirstPacketData Parse(ReadOnlySpan<byte> firstPacket)
        => Parse(firstPacket, ReadOnlySpan<byte>.Empty);

    public FirstPacketData Parse(ReadOnlySpan<byte> firstPacket, ReadOnlySpan<byte> mtProxySecret)
    {
        if (firstPacket.IsEmpty)
        {
            return NeedMoreData();
        }

        // Detect TLS 1.3 ClientHello (0x16 0x03 0x01) for FakeTLS MTProxy connections.
        if (firstPacket.Length >= 3 && FakeTlsHandshake.IsTlsClientHelloPrefix(firstPacket))
        {
            return new FirstPacketData
            {
                ProtocolType = ProtocolType.Unknown,
                IsFakeTlsClientHello = true
            };
        }

        if (firstPacket[0] == AbridgedFlag)
        {
            return CreateUnobfuscated(ProtocolType.Abridge, 1);
        }

        if (firstPacket.Length < 4)
        {
            return NeedMoreData();
        }

        var firstInt = BinaryPrimitives.ReadUInt32LittleEndian(firstPacket);
        switch (firstInt)
        {
            case IntermediateTag:
                return CreateUnobfuscated(ProtocolType.Intermediate, 4);
            case PaddedIntermediateTag:
                return CreateUnobfuscated(ProtocolType.PaddedIntermediate, 4);
            case HttpHead or HttpPost or HttpGet or HttpOptions or TlsClientHello:
                logger.LogWarning("Unsupported protocol on MTProto TCP port, first int: {FirstInt:x8}", firstInt);
                return new FirstPacketData { ProtocolType = ProtocolType.Unknown };
        }

        if (firstPacket.Length < 8)
        {
            return NeedMoreData();
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(firstPacket[4..]) == 0)
        {
            // Full transport: there is no prefix, the bytes belong to the first frame (len, seqno = 0).
            return CreateUnobfuscated(ProtocolType.Full, 0);
        }

        if (firstPacket.Length < ConnectionPrefixBytes)
        {
            return NeedMoreData();
        }

        return ParseObfuscated(firstPacket[..ConnectionPrefixBytes], mtProxySecret);
    }

    private FirstPacketData ParseObfuscated(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> mtProxySecret)
    {
        // When an MTProxy 16-byte secret is configured, try secret-derived keys first:
        //   key = SHA256(rawKey || secret16) (per TDLib TcpTransport::ObfuscatedTransport::init).
        if (mtProxySecret.Length == 16)
        {
            var proxyResult = TryParseObfuscatedWithSecret(nonce, mtProxySecret);
            if (proxyResult.ProtocolType != ProtocolType.Unknown)
            {
                return proxyResult;
            }
        }

        // Standard direct obfuscated2 (no proxy secret).
        return TryParseObfuscatedWithSecret(nonce, ReadOnlySpan<byte>.Empty);
    }

    private FirstPacketData TryParseObfuscatedWithSecret(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> secret16)
    {
        var sendKey = DeriveKey(nonce.Slice(8, 32), secret16);
        var sendIv = nonce.Slice(40, 16).ToArray();

        Span<byte> reversedBytes = stackalloc byte[48];
        nonce.Slice(8, 48).CopyTo(reversedBytes);
        reversedBytes.Reverse();

        var receiveKey = DeriveKey(reversedBytes[..32], secret16);
        var receiveIv = reversedBytes.Slice(32, 16).ToArray();

        Span<byte> decryptedNonce = stackalloc byte[ConnectionPrefixBytes];
        aesHelper.CtrEncrypt(nonce, decryptedNonce, sendKey, sendIv, 0);

        var data = new FirstPacketData
        {
            ObfuscationEnabled = true,
            ProtocolBufferLength = ConnectionPrefixBytes,
            SendCount = ConnectionPrefixBytes
        };

        var protocolTag = BinaryPrimitives.ReadUInt32LittleEndian(decryptedNonce.Slice(56, 4));
        data.ProtocolType = protocolTag switch
        {
            AbridgedTag => ProtocolType.Abridge,
            IntermediateTag => ProtocolType.Intermediate,
            PaddedIntermediateTag => ProtocolType.PaddedIntermediate,
            FullTag => ProtocolType.Full,
            _ => ProtocolType.Unknown
        };

        if (data.ProtocolType == ProtocolType.Unknown)
        {
            if (secret16.IsEmpty)
            {
                logger.LogWarning("Unknown obfuscated protocol tag: {ProtocolTag:x8}", protocolTag);
            }

            return data;
        }

        data.SendKey = sendKey;
        data.SendIv = sendIv;
        data.ReceiveKey = receiveKey;
        data.ReceiveIv = receiveIv;
        data.DcId = BinaryPrimitives.ReadInt16LittleEndian(decryptedNonce.Slice(60, 2));

        logger.LogDebug("[{ProtocolType}](Obfuscated, mtproxy={HasSecret}) detected, dc id field: {DcId}",
            data.ProtocolType,
            !secret16.IsEmpty,
            data.DcId);

        return data;
    }

    private static byte[] DeriveKey(ReadOnlySpan<byte> rawKey32, ReadOnlySpan<byte> secret16)
    {
        if (secret16.IsEmpty)
        {
            return rawKey32.ToArray();
        }

        Span<byte> combined = stackalloc byte[48];
        rawKey32.CopyTo(combined[..32]);
        secret16.CopyTo(combined[32..]);
        return SHA256.HashData(combined);
    }

    private FirstPacketData CreateUnobfuscated(ProtocolType protocolType, int prefixLength)
    {
        logger.LogDebug("[{ProtocolType}](UnObfuscation) detected", protocolType);

        return new FirstPacketData
        {
            ObfuscationEnabled = false,
            ProtocolType = protocolType,
            ProtocolBufferLength = prefixLength
        };
    }

    private static FirstPacketData NeedMoreData()
    {
        return new FirstPacketData { NeedMoreData = true };
    }
}
