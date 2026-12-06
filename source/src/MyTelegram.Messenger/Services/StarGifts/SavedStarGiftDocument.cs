using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace MyTelegram.Messenger.Services.StarGifts;

/// <summary>
/// Stored in MongoDB collection "saved-star-gifts"
/// </summary>
public class SavedStarGiftDocument
{
    [BsonId]
    public ObjectId Id { get; set; }

    public long OwnerUserId { get; set; }   // recipient (user)
    public long OwnerChannelId { get; set; } // recipient (channel)
    public long FromUserId { get; set; }    // sender
    public int MessageId { get; set; }      // service message id in recipient's chat

    /// <summary>
    /// Id of the sender's own copy of the gift service message (in the sender's numbering). 0 when the
    /// gift was sent to oneself or by the system. Used to keep both copies of the message in sync.
    /// </summary>
    public int SenderMessageId { get; set; }

    /// <summary>Owner of <see cref="SenderMessageId"/>: the user whose chat holds the sender copy.</summary>
    public long SenderMessageOwnerId { get; set; }

    /// <summary>Peer the gift service message lives in, from the recipient's side (the sender, or self).</summary>
    public long MessagePeerUserId { get; set; }

    /// <summary>Position among pinned gifts (lower first), meaningful only when <see cref="PinnedToTop"/>.</summary>
    public int PinnedOrder { get; set; }

    /// <summary>The upgrade was prepaid by someone other than the original sender.</summary>
    public bool UpgradeSeparate { get; set; }

    /// <summary>The gift was converted to Stars (kept so the service message can be re-rendered).</summary>
    public bool Converted { get; set; }

    /// <summary>
    /// For a collectible created by an upgrade: the copies of the original <c>messageActionStarGift</c>
    /// (owner's id, and the sender's id with its owner), marked <c>upgraded</c> once the upgrade
    /// message exists.
    /// </summary>
    public int UpgradedFromMessageId { get; set; }
    public int UpgradedFromSenderMessageId { get; set; }
    public long UpgradedFromSenderOwnerId { get; set; }

    /// <summary>Peer of a channel that sent the gift (0 when sent by a user).</summary>
    public long FromChannelId { get; set; }

    /// <summary>
    /// Stable 32-bit id used as <c>msg_id</c> when the gift is not anchored to a service message
    /// (<see cref="MessageId"/> == 0). Allocated lazily by
    /// <see cref="SavedStarGiftMsgIdHelper"/>; 0 means "not allocated yet".
    /// </summary>
    public int LocalMsgId { get; set; }
    public long GiftId { get; set; }
    public long Stars { get; set; }
    public long ConvertStars { get; set; }
    public long? UpgradeStars { get; set; }
    public bool NameHidden { get; set; }
    public bool Saved { get; set; }         // displayed on profile
    public int Date { get; set; }
    public string? MessageText { get; set; }
    // Item 14: preserve custom-emoji / formatting entities of the gift comment so the
    // recipient sees the same animated emojis and styling the sender typed.
    public TVector<IMessageEntity>? MessageEntities { get; set; }
    public long RandomId { get; set; }

    /// <summary>
    /// random_id of the service message that delivered (or, for collectibles, last re-delivered) this
    /// gift. The query server matches it to record <see cref="MessageId"/> and <see cref="SenderMessageId"/>.
    /// </summary>
    public long MessageRandomId { get; set; }
    public bool PinnedToTop { get; set; }
    public bool? ChatNotificationsEnabled { get; set; } // channel-only
    public bool IsUnique { get; set; }   // upgraded to collectible
    public string? UniqueSlug { get; set; }
    public bool IsAuction { get; set; }
    public int? GiftNum { get; set; }
    public bool PrepaidUpgrade { get; set; }
    public string? PrepaidUpgradeHash { get; set; }
    public int? CanTransferAt { get; set; } // Unix timestamp - can't transfer before this date
    public int? CanResellAt { get; set; }  // won from auction — cannot be resold

    // Layer 223+ craft field
    public int? CanCraftAt { get; set; }   // Unix timestamp - can't craft before this date

    // Sticker fields
    public long DocumentId { get; set; }
    public long DocumentAccessHash { get; set; }
    public byte[] FileReference { get; set; } = [];
    public int DocumentDate { get; set; }
    public string MimeType { get; set; } = "application/x-tgsticker";
    public long DocumentSize { get; set; }
    public int DcId { get; set; }
}
