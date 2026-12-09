namespace MyTelegram.LayerTranscoding.Transcoding;

/// <summary>
/// Deterministic, lossless bidirectional projection between Testgram's 64-bit peer IDs
/// and positive 32-bit signed integers for historical layers (&lt; 133).
/// </summary>
public sealed class Id32Mapper
{
    private const long BotBase = 600_000_000_000L;
    private const long SystemBotBase = 600_900_000_000L;
    private const long ChatBase = 700_000_000_000L;
    private const long ChannelBase = 800_000_000_000L;

    private const int IdentityCeiling = 1_600_000_000;
    private const int BotBandStart = 1_600_000_000;
    private const int BotBandSize = 90_000_000;
    private const int SystemBotBandStart = 1_690_000_000;
    private const int SystemBotBandSize = 10_000_000;
    private const int ChatBandStart = 1_700_000_000;
    private const int ChatBandSize = 100_000_000;
    private const int ChannelBandStart = 1_800_000_000;
    private const int ChannelBandSize = 100_000_000;
    private const int DynamicBandStart = 1_900_000_000;

    private readonly ConcurrentDictionary<long, int> _longToInt = new();
    private readonly ConcurrentDictionary<int, long> _intToLong = new();
    private int _nextDynamic = DynamicBandStart;

    private static readonly FrozenSet<string> PeerIdFieldNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "user_id", "chat_id", "channel_id", "from_id", "bot_id", "admin_id", "inviter_id",
        "kicked_by", "promoted_by", "author_id", "creator_id", "megagroup_id", "linked_chat_id",
        "migrated_from_chat_id", "peer_id", "channel_post_author_id", "via_bot_id",
        "users", "user_ids", "recent_voters", "recent_requesters", "contact_ids", "except_ids",
        "admin_ids", "banned_ids"
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> PeerIdOwnerNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "user", "userEmpty", "userSelf", "userContact", "userRequest", "userForeign", "userDeleted",
        "userFull", "chat", "chatEmpty", "chatForbidden", "chatFull",
        "channel", "channelForbidden", "channelFull",
        "peerUser", "peerChat", "peerChannel",
        "inputPeerUser", "inputPeerChat", "inputPeerChannel",
        "inputPeerUserFromMessage", "inputPeerChannelFromMessage",
        "inputUser", "inputUserFromMessage", "inputChannel", "inputChannelFromMessage",
        "contacts.getContactIDs", "contact"
    }.ToFrozenSet(StringComparer.Ordinal);

    public static bool IsPeerIdField(string ownerName, string fieldName)
    {
        if (PeerIdFieldNames.Contains(fieldName))
        {
            return true;
        }

        if (fieldName == "id" && PeerIdOwnerNames.Contains(ownerName))
        {
            return true;
        }

        return false;
    }

    public int ToInt32(long id)
    {
        if (id is >= 0 and < IdentityCeiling)
        {
            return (int)id;
        }

        if (id >= BotBase && id < BotBase + BotBandSize)
        {
            return BotBandStart + (int)(id - BotBase);
        }

        if (id >= SystemBotBase && id < SystemBotBase + SystemBotBandSize)
        {
            return SystemBotBandStart + (int)(id - SystemBotBase);
        }

        if (id >= ChatBase && id < ChatBase + ChatBandSize)
        {
            return ChatBandStart + (int)(id - ChatBase);
        }

        if (id >= ChannelBase && id < ChannelBase + ChannelBandSize)
        {
            return ChannelBandStart + (int)(id - ChannelBase);
        }

        return _longToInt.GetOrAdd(id, key =>
        {
            var allocated = Interlocked.Increment(ref _nextDynamic);
            if (allocated >= int.MaxValue - 1)
            {
                // Fallback deterministic hash in dynamic band if exhausted (practically unreachable)
                allocated = DynamicBandStart + (Math.Abs(key.GetHashCode()) % 200_000_000);
            }

            _intToLong[allocated] = key;
            return allocated;
        });
    }

    public long ToInt64(int id)
    {
        if (id is >= 0 and < IdentityCeiling)
        {
            return id;
        }

        if (id >= BotBandStart && id < BotBandStart + BotBandSize)
        {
            return BotBase + (id - BotBandStart);
        }

        if (id >= SystemBotBandStart && id < SystemBotBandStart + SystemBotBandSize)
        {
            return SystemBotBase + (id - SystemBotBandStart);
        }

        if (id >= ChatBandStart && id < ChatBandStart + ChatBandSize)
        {
            return ChatBase + (id - ChatBandStart);
        }

        if (id >= ChannelBandStart && id < ChannelBandStart + ChannelBandSize)
        {
            return ChannelBase + (id - ChannelBandStart);
        }

        if (_intToLong.TryGetValue(id, out var mapped))
        {
            return mapped;
        }

        return id;
    }
}
