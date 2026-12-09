using System.Buffers.Binary;
using System.Security.Cryptography;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.Device;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

/// <summary>
/// Binds a temporary authorization key <code>temp_auth_key_id</code> to the permanent authorization key <code>perm_auth_key_id</code>. Each permanent key may only be bound to one temporary key at a time, binding a new temporary key overwrites the previous one.For more information, see <a href="https://corefork.telegram.org/api/pfs">Perfect Forward Secrecy</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/auth.bindTempAuthKey"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class BindTempAuthKeyHandler(
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IMongoDatabase? database = null,
    IAesHelper? aesHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Auth.RequestBindTempAuthKey, IBool>
{
    private const uint BindAuthKeyInnerConstructorId = 0x75a3f765;
    private const string AuthKeyCollectionName = "eventflow-authkeyreadmodel";

    protected override async Task<IBool> HandleCoreAsync(IRequestInput input,
        MyTelegram.Schema.Auth.RequestBindTempAuthKey obj)
    {
        if (obj.EncryptedMessage.Length == 0)
        {
            RpcErrors.RpcErrors400.EncryptedMessageInvalid.ThrowRpcError();
        }

        TBindAuthKeyInner? inner = await TryParseOrDecryptInnerAsync(obj);

        if (inner == null
            || inner.TempAuthKeyId != input.AuthKeyId
            || inner.PermAuthKeyId != obj.PermAuthKeyId
            || inner.Nonce != obj.Nonce
            || inner.ExpiresAt != obj.ExpiresAt
            || (input.SessionId != 0 && inner.TempSessionId != input.SessionId))
        {
            RpcErrors.RpcErrors400.EncryptedMessageInvalid.ThrowRpcError();
        }

        // Perm-key existence: the perm key must correspond to an existing session/device.
        var device = await queryProcessor.ProcessAsync(new GetDeviceByAuthKeyIdQuery(obj.PermAuthKeyId));
        if (device == null)
        {
            RpcErrors.RpcErrors401.AuthKeyPermEmpty.ThrowRpcError();
        }

        if (obj.ExpiresAt <= DateTime.UtcNow.ToTimestamp())
        {
            RpcErrors.RpcErrors400.EncryptedMessageInvalid.ThrowRpcError();
        }

        // Record/refresh the binding, overwriting any prior temp binding and storing the expiry.
        await commandBus.PublishAsync(new BindTempAuthKeyCommand(
            DeviceId.Create(obj.PermAuthKeyId),
            obj.PermAuthKeyId,
            input.AuthKeyId,
            obj.ExpiresAt));

        return new TBoolTrue();
    }

    private async Task<TBindAuthKeyInner?> TryParseOrDecryptInnerAsync(MyTelegram.Schema.Auth.RequestBindTempAuthKey obj)
    {
        if (TryParsePlaintextInner(obj.EncryptedMessage, out var plainInner))
        {
            return plainInner;
        }

        // Encrypted MTProto 1.0 message path: perm_auth_key_id(8) + msg_key(16) + AES-256-IGE ciphertext(>=48, multiple of 16).
        // See https://corefork.telegram.org/api/pfs#binding-temporary-and-permanent-authorization-keys
        if (database == null || aesHelper == null || !TryReadEncryptedHeaderAuthKeyId(obj.EncryptedMessage.Span, out var messageAuthKeyId))
        {
            return null;
        }

        if (messageAuthKeyId != obj.PermAuthKeyId)
        {
            return null;
        }

        var permAuthKeyBytes = await LoadPermAuthKeyBytesAsync(obj.PermAuthKeyId);
        if (permAuthKeyBytes == null || permAuthKeyBytes.Length != 256)
        {
            return null;
        }

        return DecryptInnerMessage(obj.EncryptedMessage.Span, permAuthKeyBytes, aesHelper);
    }

    private static bool TryParsePlaintextInner(ReadOnlyMemory<byte> encryptedMessage, out TBindAuthKeyInner? inner)
    {
        var span = encryptedMessage.Span;
        if (span.Length >= 40 && BinaryPrimitives.ReadUInt32LittleEndian(span) == BindAuthKeyInnerConstructorId)
        {
            try
            {
                inner = encryptedMessage.ToTObject<TBindAuthKeyInner>();
                return true;
            }
            catch
            {
                inner = null;
                return false;
            }
        }

        inner = null;
        return false;
    }

    private static bool TryReadEncryptedHeaderAuthKeyId(ReadOnlySpan<byte> span, out long authKeyId)
    {
        if (span.Length < 24 + 48 || (span.Length - 24) % 16 != 0)
        {
            authKeyId = 0;
            return false;
        }

        authKeyId = BinaryPrimitives.ReadInt64LittleEndian(span[..8]);
        return true;
    }

    internal static TBindAuthKeyInner? DecryptInnerMessage(
        ReadOnlySpan<byte> span,
        byte[] permAuthKeyBytes,
        IAesHelper aesHelper)
    {
        var msgKey = span.Slice(8, 16);
        var encryptedPayload = span[24..];

        var aesKey = new byte[32];
        Span<byte> aesIv = stackalloc byte[32];
        DeriveMtProto1AesKeyAndIv(permAuthKeyBytes, msgKey, aesKey, aesIv);

        var plaintext = new byte[encryptedPayload.Length];
        try
        {
            aesHelper.DecryptIge(encryptedPayload, aesKey, aesIv, plaintext);

            // Inner MTProto 1.0 header: salt(8) + session_id(8) + msg_id(8) + seq_no(4) + msg_len(4) = 32 bytes
            var messageDataLength = BinaryPrimitives.ReadInt32LittleEndian(plaintext.AsSpan(28, 4));
            if (messageDataLength < 40 || 32 + messageDataLength > plaintext.Length)
            {
                return null;
            }

            var paddingLength = plaintext.Length - (32 + messageDataLength);
            if (paddingLength is < 0 or > 15)
            {
                return null;
            }

            Span<byte> sha1 = stackalloc byte[20];
            SHA1.HashData(plaintext.AsSpan(0, 32 + messageDataLength), sha1);
            if (!CryptographicOperations.FixedTimeEquals(sha1.Slice(4, 16), msgKey))
            {
                return null;
            }

            ReadOnlyMemory<byte> innerSlice = plaintext.AsMemory(32, messageDataLength);
            return innerSlice.ToTObject<TBindAuthKeyInner>();
        }
        catch
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aesKey);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private async Task<byte[]?> LoadPermAuthKeyBytesAsync(long permAuthKeyId)
    {
        var doc = await database!
            .GetCollection<BsonDocument>(AuthKeyCollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("AuthKeyId", permAuthKeyId))
            .Project(Builders<BsonDocument>.Projection.Include("Data"))
            .FirstOrDefaultAsync();

        if (doc == null || !doc.TryGetValue("Data", out var dataVal))
        {
            return null;
        }

        return dataVal.BsonType switch
        {
            BsonType.Binary => dataVal.AsBsonBinaryData.Bytes,
            BsonType.Array => dataVal.AsBsonArray.Select(x => (byte)x.AsInt32).ToArray(),
            _ => null
        };
    }

    internal static void DeriveMtProto1AesKeyAndIv(
        ReadOnlySpan<byte> authKey,
        ReadOnlySpan<byte> msgKey,
        Span<byte> aesKey,
        Span<byte> aesIv)
    {
        // MTProto 1.0 KDF (always used by auth.bindTempAuthKey per https://corefork.telegram.org/api/pfs):
        // sha1_a = SHA1(msg_key + substr(auth_key, 0, 32))
        // sha1_b = SHA1(substr(auth_key, 32, 16) + msg_key + substr(auth_key, 48, 16))
        // sha1_c = SHA1(substr(auth_key, 64, 32) + msg_key)
        // sha1_d = SHA1(msg_key + substr(auth_key, 96, 32))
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
