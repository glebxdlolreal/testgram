using MongoDB.Bson.Serialization.Attributes;

namespace MyTelegram.Messenger.Services.TwoFactor;

/// <summary>
/// Persisted hashed temporary payment password issued by <c>account.getTmpPassword</c>.
/// MongoDB TTL index on <see cref="ValidUntil"/> automatically evicts expired tokens.
/// </summary>
public sealed class TmpPasswordDocument
{
    [BsonId]
    public string Id { get; set; } = null!;

    public long UserId { get; set; }

    public byte[] PasswordHash { get; set; } = null!;

    public DateTime CreatedAt { get; set; }

    public DateTime ValidUntil { get; set; }
}
