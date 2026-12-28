using MyTelegram.Domain.Shared;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Services.Bots;

/// <summary>Private short-lived TL payloads, outside the dialog and message history.</summary>
internal sealed class EphemeralStore(IConnectionMultiplexer redis, IMessageEncryptionHelper encryption) : ITransientDependency
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    private readonly IDatabase cache = redis.GetDatabase();

    internal sealed record Entry(RedisKey Key, RedisValue Value, TEphemeralMessage Message);
    private static RedisKey Key(long chat, int id) => $"ephemeral:message:{chat}:{id}";

    internal RedisValue Encode(long chat, TEphemeralMessage message)
    {
        var payload = Convert.ToBase64String(message.ToBytes()!);
        return encryption.IsEnabled ? encryption.Encrypt(chat, payload) : payload;
    }

    public async Task<int> AllocateAsync(long chat, long author, long randomId)
    {
        if (!await cache.StringSetAsync($"ephemeral:sent:{author}:{randomId}", 1, Lifetime, keepTtl: false, when: When.NotExists))
            RpcErrors.RpcErrors500.RandomIdDuplicate.ThrowRpcError();
        // Android reserves the upper four bits of message IDs.
        return (int)(await cache.StringIncrementAsync($"ephemeral:seq:{chat}") % 0x0fffffff) + 1;
    }

    public async Task CreateAsync(long chat, long author, long randomId, TEphemeralMessage message)
    {
        message.Id = await AllocateAsync(chat, author, randomId);
        var key = Key(chat, message.Id);
        var tx = cache.CreateTransaction();
        tx.AddCondition(Condition.KeyNotExists(key));
        _ = tx.StringSetAsync(key, Encode(chat, message), Lifetime);
        if (message.FromId is TPeerUser from && from.UserId == author)
        {
            var index = Index(author, message.ReceiverId, message.Id);
            _ = tx.SetAddAsync(index, chat);
            _ = tx.KeyExpireAsync(index, Lifetime);
        }
        if (!await tx.ExecuteAsync()) RpcErrors.RpcErrors500.RandomIdDuplicate.ThrowRpcError();
    }

    private static RedisKey Index(long author, long receiver, int id) => $"ephemeral:pair:{author}:{receiver}:{id}";

    public async Task<long> ResolveChatAsync(long author, long receiver, int id)
    {
        // IDs are local to a chat. Never guess between two chats sharing the same pair and ID.
        var chats = await cache.SetMembersAsync(Index(author, receiver, id));
        if (chats.Length != 1) RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
        return (long)chats[0];
    }

    internal TEphemeralMessage Decode(long chat, int id, RedisValue value)
    {
        var payload = encryption.IsEnabled ? encryption.Decrypt(chat, id, (byte[])value!) : value.ToString();
        return Convert.FromBase64String(payload).ToTObject<TEphemeralMessage>()!;
    }

    private static bool Matches(IPeer? target, Peer chat) => target switch
    {
        TPeerChannel channel => chat.PeerType == PeerType.Channel && channel.ChannelId == chat.PeerId,
        TPeerChat group => chat.PeerType == PeerType.Chat && group.ChatId == chat.PeerId,
        _ => false
    };

    public async Task<Entry> ReadAsync(Peer chat, int id, long? author, long receiver, bool reply = false)
    {
        var key = Key(chat.PeerId, id);
        var value = await cache.StringGetAsync(key);
        if (!value.IsNullOrEmpty)
        {
            var message = Decode(chat.PeerId, id, value);
            if (message.Id == id && message.ReceiverId == receiver && Matches(message.PeerId, chat) &&
                (message.FromId is TPeerUser from ? author == null || from.UserId == author :
                    author == null && Matches(message.FromId, chat)))
                return new(key, value, message);
        }
        (reply ? RpcErrors.RpcErrors400.ReplyMessageIdInvalid : RpcErrors.RpcErrors400.MessageIdInvalid).ThrowRpcError();
        return null!;
    }

    public async Task<TEphemeralMessage[]> ReadForForwardAsync(Peer peer, long user, IReadOnlyList<int> ids)
    {
        var values = await cache.StringGetAsync(ids.Select(id => Key(peer.PeerId, id)).ToArray());
        var messages = new TEphemeralMessage[ids.Count];
        for (var i = 0; i < ids.Count; ++i)
        {
            if (values[i].IsNullOrEmpty) RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
            var message = Decode(peer.PeerId, ids[i], values[i]);
            if (message.Id != ids[i] || message.WelcomeTemplate || !Matches(message.PeerId, peer) ||
                (message.ReceiverId != user && (message.FromId as TPeerUser)?.UserId != user))
                RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
            if (message.Noforwards) RpcErrors.RpcErrors406.ChatForwardsRestricted.ThrowRpcError();
            messages[i] = message;
        }
        return messages;
    }

    public async Task ChangeAsync(long chat, Entry entry, bool delete)
    {
        // An edit must never resurrect a deleted/expired message or extend its lifetime.
        var tx = cache.CreateTransaction();
        tx.AddCondition(Condition.StringEqual(entry.Key, entry.Value));
        if (delete && entry.Message.FromId is TPeerUser author)
            _ = tx.SetRemoveAsync(Index(author.UserId, entry.Message.ReceiverId, entry.Message.Id), chat);
        var write = delete ? tx.KeyDeleteAsync(entry.Key)
            : tx.StringSetAsync(entry.Key, Encode(chat, entry.Message), expiry: null, keepTtl: true, when: When.Exists);
        if (!await tx.ExecuteAsync() || !await write) RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
    }
}
