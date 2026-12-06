using MongoDB.Bson.Serialization.Attributes;

namespace MyTelegram.Messenger.Services;

[BsonIgnoreExtraElements]
public class PrivateChatNoForwardsDocument
{
    public long UserId1 { get; set; }
    public long UserId2 { get; set; }
    public bool Enabled { get; set; }
    public long EnabledByUserId { get; set; }
    public int UpdatedAt { get; set; }

    // Legacy schema fields retained for backward-compatible reads and migration.
    public long OwnerUserId { get; set; }
    public long PeerUserId { get; set; }
}
