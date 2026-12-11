using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.PaidMessages;

internal static class NoPaidMessagesTokens
{
    private const string Collection = "no_paid_messages_tokens";
    private const int RotationSeconds = 30;

    public static async Task<TExportedNoPaidMessagesToken> ExportAsync(IMongoDatabase db, long owner, string? username,
        string domain, bool temporary, bool revoke, int now)
    {
        var secret = new BsonBinaryData(RandomNumberGenerator.GetBytes(32));
        var contact = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(24));
        var u = Builders<BsonDocument>.Update;
        var update = revoke ? u.Set("Secret", secret).Set("ContactToken", contact)
            : u.SetOnInsert("Secret", secret).SetOnInsert("ContactToken", contact);
        var row = await db.GetCollection<BsonDocument>(Collection).FindOneAndUpdateAsync(
            Builders<BsonDocument>.Filter.Eq("_id", owner), update,
            new FindOneAndUpdateOptions<BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After });
        var expires = temporary ? now - now % RotationSeconds + 2 * RotationSeconds : 0;
        var token = Base64Url.EncodeToString(Sign(row, expires));
        var profile = string.IsNullOrEmpty(username) ? $"contact/{row["ContactToken"].AsString}" : username;
        return new TExportedNoPaidMessagesToken
        {
            Token = token, Url = $"{domain}/{profile}?free={token}", Expires = temporary ? expires : null
        };
    }

    public static async Task<bool> CheckAsync(IMongoDatabase db, long owner, string token, int now)
    {
        if (token?.Length != 48 || !Base64Url.IsValid(token))
            return false;
        var data = Base64Url.DecodeFromChars(token);
        var expires = BinaryPrimitives.ReadInt32LittleEndian(data);
        if (expires != 0 && expires <= now) return false;
        var row = await db.GetCollection<BsonDocument>(Collection)
            .Find(Builders<BsonDocument>.Filter.Eq("_id", owner)).FirstOrDefaultAsync();
        return row != null && CryptographicOperations.FixedTimeEquals(data, Sign(row, expires));
    }

    public static async Task<long?> ResolveContactAsync(IMongoDatabase db, string token)
    {
        var row = await db.GetCollection<BsonDocument>(Collection)
            .Find(Builders<BsonDocument>.Filter.Eq("ContactToken", token))
            .Project(Builders<BsonDocument>.Projection.Include("_id")).FirstOrDefaultAsync();
        return row?["_id"].ToInt64();
    }

    private static byte[] Sign(BsonDocument row, int expires)
    {
        var bytes = new byte[36];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, expires);
        HMACSHA256.HashData(row["Secret"].AsBsonBinaryData.Bytes, bytes.AsSpan(0, 4), bytes.AsSpan(4));
        return bytes;
    }
}
