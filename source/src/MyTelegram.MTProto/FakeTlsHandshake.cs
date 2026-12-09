using System.Security.Cryptography;

namespace MyTelegram.MTProto;

/// <summary>
/// Implements MTProxy FakeTLS (<c>0xee</c>) TLS 1.3 ClientHello authentication, ServerHello synthesis,
/// and post-handshake TLS ApplicationData (<c>0x17 0x03 0x03</c>) record framing/unframing.
/// Compatible with TDLib <c>TlsInit</c> / official Telegram clients.
/// </summary>
public static class FakeTlsHandshake
{
    public const int TlsRecordHeaderLength = 5;
    public const int MaxTlsRecordPayload = 16384;
    private const int ClientRandomOffset = 11; // 5 (TLS record) + 4 (Handshake hdr) + 2 (legacy_version 0x0303)
    private const int ClientRandomLength = 32;
    private const int MinClientHelloLength = ClientRandomOffset + ClientRandomLength + 1;

    public static bool IsTlsClientHelloPrefix(ReadOnlySpan<byte> data)
    {
        return data.Length >= 3 && data[0] == 0x16 && data[1] == 0x03 && data[2] == 0x01;
    }

    /// <summary>
    /// Validates an incoming FakeTLS ClientHello record against <paramref name="secret16"/> and
    /// builds the exact TDLib-verified ServerHello + ChangeCipherSpec + ApplicationData response.
    /// </summary>
    public static bool TryHandleClientHello(
        ReadOnlySpan<byte> buffer,
        ReadOnlySpan<byte> secret16,
        DateTimeOffset now,
        int maxClockSkewSeconds,
        out int consumedBytes,
        out byte[]? serverResponse,
        out bool needMoreData,
        out string? error)
    {
        consumedBytes = 0;
        serverResponse = null;
        needMoreData = false;
        error = null;

        if (secret16.Length != 16)
        {
            error = "MTProxy secret must be 16 bytes";
            return false;
        }

        if (buffer.Length < TlsRecordHeaderLength)
        {
            needMoreData = true;
            return false;
        }

        if (!IsTlsClientHelloPrefix(buffer))
        {
            error = "Not a TLS 1.3 ClientHello record (expected 0x160301)";
            return false;
        }

        var recordLen = BinaryPrimitives.ReadUInt16BigEndian(buffer.Slice(3, 2));
        var totalLen = TlsRecordHeaderLength + recordLen;
        if (recordLen < MinClientHelloLength - TlsRecordHeaderLength || totalLen > 4096)
        {
            error = $"Invalid FakeTLS ClientHello record length: {recordLen}";
            return false;
        }

        if (buffer.Length < totalLen)
        {
            needMoreData = true;
            return false;
        }

        var record = buffer[..totalLen];
        if (record[5] != 0x01) // HandshakeType.client_hello
        {
            error = $"Expected TLS ClientHello handshake type 0x01, got 0x{record[5]:x2}";
            return false;
        }

        var clientRandom = record.Slice(ClientRandomOffset, ClientRandomLength);

        // Copy record, zero out client_random, compute HMAC-SHA256(secret16, zeroedRecord).
        var zeroed = record.ToArray();
        zeroed.AsSpan(ClientRandomOffset, ClientRandomLength).Clear();
        Span<byte> digest = stackalloc byte[32];
        HMACSHA256.HashData(secret16, zeroed, digest);

        // First 28 bytes of client_random must match digest[0..28] in constant time.
        if (!CryptographicOperations.FixedTimeEquals(clientRandom[..28], digest[..28]))
        {
            error = "FakeTLS ClientHello HMAC mismatch";
            return false;
        }

        // Last 4 bytes are XORed with client unix timestamp (little-endian uint32).
        Span<byte> tsBytes = stackalloc byte[4];
        for (var i = 0; i < 4; i++)
        {
            tsBytes[i] = (byte)(clientRandom[28 + i] ^ digest[28 + i]);
        }

        var clientTimestamp = BinaryPrimitives.ReadUInt32LittleEndian(tsBytes);
        if (maxClockSkewSeconds > 0)
        {
            var nowUnix = now.ToUnixTimeSeconds();
            var diff = Math.Abs(nowUnix - clientTimestamp);
            // Allow small relative timestamps (< 10_000_000) used by some clients before clock sync.
            if (clientTimestamp >= 10_000_000 && diff > maxClockSkewSeconds)
            {
                error = $"FakeTLS ClientHello timestamp skew too large: {diff}s";
                return false;
            }
        }

        // Extract session_id from ClientHello (right after client_random) to echo back in ServerHello.
        var sessionIdLenOffset = ClientRandomOffset + ClientRandomLength;
        ReadOnlySpan<byte> sessionId = ReadOnlySpan<byte>.Empty;
        if (sessionIdLenOffset < record.Length)
        {
            var sessionIdLen = record[sessionIdLenOffset];
            if (sessionIdLen <= 32 && sessionIdLenOffset + 1 + sessionIdLen <= record.Length)
            {
                sessionId = record.Slice(sessionIdLenOffset + 1, sessionIdLen);
            }
        }

        serverResponse = BuildServerHelloResponse(secret16, clientRandom, sessionId);
        consumedBytes = totalLen;
        return true;
    }

    /// <summary>
    /// Builds the FakeTLS ServerHello + ChangeCipherSpec + ApplicationData response matching TDLib's
    /// <c>TlsInit::wait_hello_response()</c>:
    /// <c>\x16\x03\x03 [len] [ServerHello]</c> + <c>\x14\x03\x03\x00\x01\x01</c> + <c>\x17\x03\x03 [len] [dummy]</c>
    /// with <c>response[11..43] = HMAC-SHA256(secret16, clientRandom || zeroedResponse)</c>.
    /// </summary>
    public static byte[] BuildServerHelloResponse(
        ReadOnlySpan<byte> secret16,
        ReadOnlySpan<byte> clientRandom,
        ReadOnlySpan<byte> sessionId)
    {
        // Build extensions: supported_versions (TLS 1.3 = 0x0304) + key_share (X25519 32-byte key).
        var x25519Public = RandomNumberGenerator.GetBytes(32);
        var extensionsLen = 6 + (4 + 2 + 2 + 32); // 6 bytes supported_versions + 40 bytes key_share = 46

        // ServerHello body: legacy_version(2) + random(32) + sid_len(1) + sid(N) + cipher(2) + comp(1) + ext_len(2) + ext(46)
        var serverHelloBodyLen = 2 + 32 + 1 + sessionId.Length + 2 + 1 + 2 + extensionsLen;
        var serverHelloHandshakeLen = 4 + serverHelloBodyLen;
        var serverHelloRecordLen = TlsRecordHeaderLength + serverHelloHandshakeLen;

        // Dummy TLS 1.3 encrypted extensions / cert ApplicationData payload (mimics typical server flight).
        var dummyAppDataLen = 64 + RandomNumberGenerator.GetInt32(128);
        var dummyAppData = RandomNumberGenerator.GetBytes(dummyAppDataLen);

        const int ccsLen = 6; // 14 03 03 00 01 01
        var totalLen = serverHelloRecordLen + ccsLen + TlsRecordHeaderLength + dummyAppDataLen;
        var response = new byte[totalLen];
        var pos = 0;

        // 1. TLS Record header: Handshake (0x16), TLS 1.2 record version (0x0303)
        response[pos++] = 0x16;
        response[pos++] = 0x03;
        response[pos++] = 0x03;
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(pos, 2), (ushort)serverHelloHandshakeLen);
        pos += 2;

        // Handshake header: ServerHello (0x02), uint24 length
        response[pos++] = 0x02;
        response[pos++] = (byte)(serverHelloBodyLen >> 16);
        response[pos++] = (byte)(serverHelloBodyLen >> 8);
        response[pos++] = (byte)serverHelloBodyLen;

        // legacy_version = 0x0303
        response[pos++] = 0x03;
        response[pos++] = 0x03;

        // server_random (32 bytes at offset 11..43): left zeroed during HMAC computation.
        pos += 32;

        // session_id echo
        response[pos++] = (byte)sessionId.Length;
        sessionId.CopyTo(response.AsSpan(pos));
        pos += sessionId.Length;

        // cipher_suite: TLS_AES_128_GCM_SHA256 (0x1301) + legacy_compression_method (0x00)
        response[pos++] = 0x13;
        response[pos++] = 0x01;
        response[pos++] = 0x00;

        // extensions length
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(pos, 2), (ushort)extensionsLen);
        pos += 2;

        // Extension: supported_versions (0x002b), len 2, TLS 1.3 (0x0304)
        response[pos++] = 0x00;
        response[pos++] = 0x2b;
        response[pos++] = 0x00;
        response[pos++] = 0x02;
        response[pos++] = 0x03;
        response[pos++] = 0x04;

        // Extension: key_share (0x0033), len 36, group x25519 (0x001d), key_len 32, key(32)
        response[pos++] = 0x00;
        response[pos++] = 0x33;
        response[pos++] = 0x00;
        response[pos++] = 0x24;
        response[pos++] = 0x00;
        response[pos++] = 0x1d;
        response[pos++] = 0x00;
        response[pos++] = 0x20;
        x25519Public.CopyTo(response.AsSpan(pos));
        pos += 32;

        // 2. ChangeCipherSpec record: 14 03 03 00 01 01
        response[pos++] = 0x14;
        response[pos++] = 0x03;
        response[pos++] = 0x03;
        response[pos++] = 0x00;
        response[pos++] = 0x01;
        response[pos++] = 0x01;

        // 3. ApplicationData record: 17 03 03 [len] [dummyAppData]
        response[pos++] = 0x17;
        response[pos++] = 0x03;
        response[pos++] = 0x03;
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(pos, 2), (ushort)dummyAppDataLen);
        pos += 2;
        dummyAppData.CopyTo(response.AsSpan(pos));

        // Stamp HMAC-SHA256(secret16, clientRandom || responseWithZeroRandom) into offset 11..43.
        var hmacInput = new byte[clientRandom.Length + response.Length];
        clientRandom.CopyTo(hmacInput.AsSpan(0, clientRandom.Length));
        response.CopyTo(hmacInput.AsSpan(clientRandom.Length));
        HMACSHA256.HashData(secret16, hmacInput, response.AsSpan(ClientRandomOffset, ClientRandomLength));

        return response;
    }

    /// <summary>
    /// Unwraps complete TLS 1.3 ChangeCipherSpec (<c>0x14</c>, ignored) and ApplicationData (<c>0x17</c>)
    /// records from <paramref name="input"/> into <paramref name="output"/>. Throws
    /// <see cref="MtpTransportException"/> on malformed record headers.
    /// </summary>
    public static int UnwrapTlsRecords(ref ReadOnlySequence<byte> input, IBufferWriter<byte> output)
    {
        var unwrapped = 0;
        Span<byte> hdr = stackalloc byte[TlsRecordHeaderLength];

        while (input.Length >= TlsRecordHeaderLength)
        {
            input.Slice(0, TlsRecordHeaderLength).CopyTo(hdr);
            var recordType = hdr[0];
            var major = hdr[1];
            var minor = hdr[2];
            var payloadLen = BinaryPrimitives.ReadUInt16BigEndian(hdr.Slice(3, 2));

            if (major != 0x03 || minor is not (0x01 or 0x03))
            {
                throw new MtpTransportException($"Invalid FakeTLS record version: 0x{major:x2}{minor:x2}");
            }

            if (recordType is not (0x14 or 0x17))
            {
                throw new MtpTransportException($"Unexpected FakeTLS record type: 0x{recordType:x2}");
            }

            if (payloadLen > MaxTlsRecordPayload + 256)
            {
                throw new MtpTransportException($"FakeTLS record length too large: {payloadLen}");
            }

            if (input.Length < TlsRecordHeaderLength + payloadLen)
            {
                break;
            }

            if (recordType == 0x17 && payloadLen > 0)
            {
                var dest = output.GetSpan(payloadLen);
                input.Slice(TlsRecordHeaderLength, payloadLen).CopyTo(dest);
                output.Advance(payloadLen);
                unwrapped += payloadLen;
            }

            input = input.Slice(TlsRecordHeaderLength + payloadLen);
        }

        return unwrapped;
    }

    /// <summary>
    /// Wraps outgoing MTProto bytes into one or more TLS 1.3 ApplicationData records (<c>0x17 0x03 0x03</c>).
    /// </summary>
    public static void WrapTlsApplicationData(ReadOnlySpan<byte> plaintext, IBufferWriter<byte> output)
    {
        var offset = 0;
        while (offset < plaintext.Length)
        {
            var chunkLen = Math.Min(MaxTlsRecordPayload, plaintext.Length - offset);
            var span = output.GetSpan(TlsRecordHeaderLength + chunkLen);
            span[0] = 0x17;
            span[1] = 0x03;
            span[2] = 0x03;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(3, 2), (ushort)chunkLen);
            plaintext.Slice(offset, chunkLen).CopyTo(span.Slice(TlsRecordHeaderLength, chunkLen));
            output.Advance(TlsRecordHeaderLength + chunkLen);
            offset += chunkLen;
        }
    }
}
