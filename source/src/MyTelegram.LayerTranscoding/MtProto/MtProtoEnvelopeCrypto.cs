namespace MyTelegram.LayerTranscoding.MtProto;

public enum MtProtoDirection
{
    ClientToServer = 0,
    ServerToClient = 8
}

public readonly record struct MtProtoEnvelope(
    long Salt,
    long SessionId,
    long MessageId,
    int SeqNo,
    byte[] MessageData,
    bool IsMtProto1);

/// <summary>
/// Encrypts and decrypts MTProto 2.0 (and decrypts legacy MTProto 1.0) encrypted message envelopes
/// per https://corefork.telegram.org/mtproto/description.
/// </summary>
public sealed class MtProtoEnvelopeCrypto(IAesHelper aesHelper)
{
    private const int InnerHeaderLength = 32; // salt(8) + session_id(8) + msg_id(8) + seq_no(4) + len(4)
    private const int MinPaddingV2 = 12;
    private const int MaxPaddingV2 = 1024;

    public bool TryDecrypt(
        ReadOnlySpan<byte> authKey,
        ReadOnlySpan<byte> msgKey,
        ReadOnlySpan<byte> encryptedData,
        MtProtoDirection direction,
        out MtProtoEnvelope envelope)
    {
        envelope = default;
        if (authKey.Length != 256 || msgKey.Length != 16 || encryptedData.Length < 48 || encryptedData.Length % 16 != 0)
        {
            return false;
        }

        // First try MTProto 2.0 (SHA-256 msg_key)
        if (TryDecryptV2(authKey, msgKey, encryptedData, direction, out envelope))
        {
            return true;
        }

        // Fallback: legacy MTProto 1.0 (SHA-1 msg_key) for ancient Layer 2..71 clients
        return TryDecryptV1(authKey, msgKey, encryptedData, out envelope);
    }

    private bool TryDecryptV2(
        ReadOnlySpan<byte> authKey,
        ReadOnlySpan<byte> msgKey,
        ReadOnlySpan<byte> encryptedData,
        MtProtoDirection direction,
        out MtProtoEnvelope envelope)
    {
        envelope = default;
        var aesKey = new byte[32];
        Span<byte> aesIv = stackalloc byte[32];
        DeriveV2AesKeyAndIv(authKey, msgKey, (int)direction, aesKey, aesIv);

        var plaintext = ArrayPool<byte>.Shared.Rent(encryptedData.Length);
        try
        {
            var plainSpan = plaintext.AsSpan(0, encryptedData.Length);
            aesHelper.DecryptIge(encryptedData, aesKey, aesIv, plainSpan);

            // Verify msg_key = SHA256(auth_key[88+x .. 88+x+32] + plaintext)[8..24]
            Span<byte> expectedMsgKey = stackalloc byte[16];
            ComputeV2MsgKey(authKey, plainSpan, (int)direction, expectedMsgKey);
            if (!CryptographicOperations.FixedTimeEquals(expectedMsgKey, msgKey))
            {
                return false;
            }

            var messageDataLen = BinaryPrimitives.ReadInt32LittleEndian(plainSpan.Slice(28, 4));
            if (messageDataLen < 4 || InnerHeaderLength + messageDataLen > plainSpan.Length)
            {
                return false;
            }

            var paddingLen = plainSpan.Length - (InnerHeaderLength + messageDataLen);
            if (paddingLen < MinPaddingV2 || paddingLen > MaxPaddingV2)
            {
                return false;
            }

            envelope = new MtProtoEnvelope(
                Salt: BinaryPrimitives.ReadInt64LittleEndian(plainSpan.Slice(0, 8)),
                SessionId: BinaryPrimitives.ReadInt64LittleEndian(plainSpan.Slice(8, 8)),
                MessageId: BinaryPrimitives.ReadInt64LittleEndian(plainSpan.Slice(16, 8)),
                SeqNo: BinaryPrimitives.ReadInt32LittleEndian(plainSpan.Slice(24, 4)),
                MessageData: plainSpan.Slice(InnerHeaderLength, messageDataLen).ToArray(),
                IsMtProto1: false);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aesKey);
            ArrayPool<byte>.Shared.Return(plaintext, clearArray: true);
        }
    }

    private bool TryDecryptV1(
        ReadOnlySpan<byte> authKey,
        ReadOnlySpan<byte> msgKey,
        ReadOnlySpan<byte> encryptedData,
        out MtProtoEnvelope envelope)
    {
        envelope = default;
        var aesKey = new byte[32];
        Span<byte> aesIv = stackalloc byte[32];
        DeriveV1AesKeyAndIv(authKey, msgKey, aesKey, aesIv);

        var plaintext = ArrayPool<byte>.Shared.Rent(encryptedData.Length);
        try
        {
            var plainSpan = plaintext.AsSpan(0, encryptedData.Length);
            aesHelper.DecryptIge(encryptedData, aesKey, aesIv, plainSpan);

            var messageDataLen = BinaryPrimitives.ReadInt32LittleEndian(plainSpan.Slice(28, 4));
            if (messageDataLen < 4 || InnerHeaderLength + messageDataLen > plainSpan.Length)
            {
                return false;
            }

            var paddingLen = plainSpan.Length - (InnerHeaderLength + messageDataLen);
            if (paddingLen is < 0 or > 15)
            {
                return false;
            }

            Span<byte> sha1 = stackalloc byte[20];
            SHA1.HashData(plainSpan[..(InnerHeaderLength + messageDataLen)], sha1);
            if (!CryptographicOperations.FixedTimeEquals(sha1.Slice(4, 16), msgKey))
            {
                return false;
            }

            envelope = new MtProtoEnvelope(
                Salt: BinaryPrimitives.ReadInt64LittleEndian(plainSpan.Slice(0, 8)),
                SessionId: BinaryPrimitives.ReadInt64LittleEndian(plainSpan.Slice(8, 8)),
                MessageId: BinaryPrimitives.ReadInt64LittleEndian(plainSpan.Slice(16, 8)),
                SeqNo: BinaryPrimitives.ReadInt32LittleEndian(plainSpan.Slice(24, 4)),
                MessageData: plainSpan.Slice(InnerHeaderLength, messageDataLen).ToArray(),
                IsMtProto1: true);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aesKey);
            ArrayPool<byte>.Shared.Return(plaintext, clearArray: true);
        }
    }

    public (byte[] MsgKey, byte[] EncryptedData) EncryptV2Parts(
        ReadOnlySpan<byte> authKey,
        in MtProtoEnvelope envelope,
        MtProtoDirection direction)
    {
        var unpaddedLen = InnerHeaderLength + envelope.MessageData.Length;
        var rem = (unpaddedLen + MinPaddingV2) % 16;
        var padLen = MinPaddingV2 + (rem == 0 ? 0 : 16 - rem);
        var totalPlainLen = unpaddedLen + padLen;

        var plain = ArrayPool<byte>.Shared.Rent(totalPlainLen);
        var aesKey = new byte[32];
        try
        {
            var plainSpan = plain.AsSpan(0, totalPlainLen);
            BinaryPrimitives.WriteInt64LittleEndian(plainSpan.Slice(0, 8), envelope.Salt);
            BinaryPrimitives.WriteInt64LittleEndian(plainSpan.Slice(8, 8), envelope.SessionId);
            BinaryPrimitives.WriteInt64LittleEndian(plainSpan.Slice(16, 8), envelope.MessageId);
            BinaryPrimitives.WriteInt32LittleEndian(plainSpan.Slice(24, 4), envelope.SeqNo);
            BinaryPrimitives.WriteInt32LittleEndian(plainSpan.Slice(28, 4), envelope.MessageData.Length);
            envelope.MessageData.CopyTo(plainSpan.Slice(InnerHeaderLength));
            RandomNumberGenerator.Fill(plainSpan.Slice(unpaddedLen, padLen));

            var msgKey = new byte[16];
            ComputeV2MsgKey(authKey, plainSpan, (int)direction, msgKey);

            Span<byte> aesIv = stackalloc byte[32];
            DeriveV2AesKeyAndIv(authKey, msgKey, (int)direction, aesKey, aesIv);

            var encrypted = new byte[totalPlainLen];
            aesHelper.EncryptIge(plainSpan, aesKey, aesIv, encrypted);
            return (msgKey, encrypted);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aesKey);
            ArrayPool<byte>.Shared.Return(plain, clearArray: true);
        }
    }

    public byte[] EncryptPacket(
        long authKeyId,
        ReadOnlySpan<byte> authKey,
        in MtProtoEnvelope envelope,
        MtProtoDirection direction,
        bool useMtProto1 = false)
    {
        var (msgKey, encrypted) = useMtProto1
            ? EncryptV1Parts(authKey, envelope)
            : EncryptV2Parts(authKey, envelope, direction);

        var packet = new byte[8 + 16 + encrypted.Length];
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(0, 8), authKeyId);
        msgKey.CopyTo(packet.AsSpan(8, 16));
        encrypted.CopyTo(packet.AsSpan(24));
        return packet;
    }

    private (byte[] MsgKey, byte[] EncryptedData) EncryptV1Parts(
        ReadOnlySpan<byte> authKey,
        in MtProtoEnvelope envelope)
    {
        var unpaddedLen = InnerHeaderLength + envelope.MessageData.Length;
        var padLen = (16 - (unpaddedLen % 16)) % 16;
        var totalPlainLen = unpaddedLen + padLen;

        var plain = ArrayPool<byte>.Shared.Rent(totalPlainLen);
        var aesKey = new byte[32];
        try
        {
            var plainSpan = plain.AsSpan(0, totalPlainLen);
            BinaryPrimitives.WriteInt64LittleEndian(plainSpan.Slice(0, 8), envelope.Salt);
            BinaryPrimitives.WriteInt64LittleEndian(plainSpan.Slice(8, 8), envelope.SessionId);
            BinaryPrimitives.WriteInt64LittleEndian(plainSpan.Slice(16, 8), envelope.MessageId);
            BinaryPrimitives.WriteInt32LittleEndian(plainSpan.Slice(24, 4), envelope.SeqNo);
            BinaryPrimitives.WriteInt32LittleEndian(plainSpan.Slice(28, 4), envelope.MessageData.Length);
            envelope.MessageData.CopyTo(plainSpan.Slice(InnerHeaderLength));
            if (padLen > 0)
            {
                RandomNumberGenerator.Fill(plainSpan.Slice(unpaddedLen, padLen));
            }

            Span<byte> sha1 = stackalloc byte[20];
            SHA1.HashData(plainSpan[..unpaddedLen], sha1);
            var msgKey = sha1.Slice(4, 16).ToArray();

            Span<byte> aesIv = stackalloc byte[32];
            DeriveV1AesKeyAndIv(authKey, msgKey, aesKey, aesIv);

            var encrypted = new byte[totalPlainLen];
            aesHelper.EncryptIge(plainSpan, aesKey, aesIv, encrypted);
            return (msgKey, encrypted);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aesKey);
            ArrayPool<byte>.Shared.Return(plain, clearArray: true);
        }
    }

    private static void ComputeV2MsgKey(ReadOnlySpan<byte> authKey, ReadOnlySpan<byte> plaintext, int x, Span<byte> msgKeyOut)
    {
        var rented = ArrayPool<byte>.Shared.Rent(32 + plaintext.Length);
        try
        {
            var span = rented.AsSpan(0, 32 + plaintext.Length);
            authKey.Slice(88 + x, 32).CopyTo(span);
            plaintext.CopyTo(span[32..]);
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(span, hash);
            hash.Slice(8, 16).CopyTo(msgKeyOut);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    private static void DeriveV2AesKeyAndIv(
        ReadOnlySpan<byte> authKey,
        ReadOnlySpan<byte> msgKey,
        int x,
        Span<byte> aesKey,
        Span<byte> aesIv)
    {
        Span<byte> buf = stackalloc byte[52];
        Span<byte> sha256A = stackalloc byte[32];
        Span<byte> sha256B = stackalloc byte[32];

        msgKey.CopyTo(buf[..16]);
        authKey.Slice(x, 36).CopyTo(buf[16..]);
        SHA256.HashData(buf, sha256A);

        authKey.Slice(40 + x, 36).CopyTo(buf[..36]);
        msgKey.CopyTo(buf[36..]);
        SHA256.HashData(buf, sha256B);

        sha256A[..8].CopyTo(aesKey[..8]);
        sha256B.Slice(8, 16).CopyTo(aesKey.Slice(8, 16));
        sha256A.Slice(24, 8).CopyTo(aesKey.Slice(24, 8));

        sha256B[..8].CopyTo(aesIv[..8]);
        sha256A.Slice(8, 16).CopyTo(aesIv.Slice(8, 16));
        sha256B.Slice(24, 8).CopyTo(aesIv.Slice(24, 8));
    }

    private static void DeriveV1AesKeyAndIv(
        ReadOnlySpan<byte> authKey,
        ReadOnlySpan<byte> msgKey,
        Span<byte> aesKey,
        Span<byte> aesIv)
    {
        Span<byte> buf = stackalloc byte[48];
        Span<byte> sha1A = stackalloc byte[20];
        Span<byte> sha1B = stackalloc byte[20];
        Span<byte> sha1C = stackalloc byte[20];
        Span<byte> sha1D = stackalloc byte[20];

        msgKey.CopyTo(buf[..16]);
        authKey[..32].CopyTo(buf[16..]);
        SHA1.HashData(buf, sha1A);

        authKey.Slice(32, 16).CopyTo(buf[..16]);
        msgKey.CopyTo(buf.Slice(16, 16));
        authKey.Slice(48, 16).CopyTo(buf[32..]);
        SHA1.HashData(buf, sha1B);

        authKey.Slice(64, 32).CopyTo(buf[..32]);
        msgKey.CopyTo(buf[32..]);
        SHA1.HashData(buf, sha1C);

        msgKey.CopyTo(buf[..16]);
        authKey.Slice(96, 32).CopyTo(buf[16..]);
        SHA1.HashData(buf, sha1D);

        sha1A[..8].CopyTo(aesKey[..8]);
        sha1B.Slice(8, 12).CopyTo(aesKey.Slice(8, 12));
        sha1C.Slice(4, 12).CopyTo(aesKey.Slice(20, 12));

        sha1A.Slice(8, 12).CopyTo(aesIv[..12]);
        sha1B[..8].CopyTo(aesIv.Slice(12, 8));
        sha1C.Slice(16, 4).CopyTo(aesIv.Slice(20, 4));
        sha1D[..8].CopyTo(aesIv.Slice(24, 8));
    }
}
