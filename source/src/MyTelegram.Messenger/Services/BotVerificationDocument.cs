using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace MyTelegram.Messenger.Services;

[BsonIgnoreExtraElements]
public class BotVerificationDocument
{
    [BsonId]
    public string Id { get; set; } = string.Empty;

    public long BotId { get; set; }

    public long Icon { get; set; }

    public string Company { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// Serialized <see cref="TVector{T}"/> of <see cref="IMessageEntity"/> for <see cref="Description"/>.
    /// Null for legacy MongoDB documents written before Layer 237 (deserialized as empty entities).
    /// </summary>
    public byte[]? EntitiesBytes { get; set; }

    public long UserId { get; set; }

    public long ChannelId { get; set; }

    public ITextWithEntities ToDescriptionTextWithEntities() =>
        new TTextWithEntities
        {
            Text = Description ?? string.Empty,
            Entities = ReadEntities(EntitiesBytes)
        };

    public TBotVerification ToBotVerification() =>
        new()
        {
            BotId = BotId,
            Icon = Icon,
            Description = ToDescriptionTextWithEntities()
        };

    public static byte[]? SerializeEntities(TVector<IMessageEntity>? entities) =>
        entities is { Count: > 0 } ? entities.ToBytes() : null;

    public static TVector<IMessageEntity> ReadEntities(byte[]? bytes)
    {
        if (bytes is not { Length: > 0 })
        {
            return [];
        }

        var buffer = new ReadOnlyMemory<byte>(bytes);
        return buffer.Read<TVector<IMessageEntity>>() ?? [];
    }
}
