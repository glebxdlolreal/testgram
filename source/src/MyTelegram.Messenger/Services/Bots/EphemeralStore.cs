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

    private RedisValue Encode(long chat, TEphemeralMessage message)
    {
        var payload = Convert.ToBase64String(message.ToBytes()!);
        return encryption.IsEnabled ? encryption.Encrypt(chat, payload) : payload;
    }

    public async Task CreateAsync(long chat, long author, long randomId, TEphemeralMessage message)
    {
        if (!await cache.StringSetAsync($"ephemeral:sent:{author}:{randomId}", 1, Lifetime, keepTtl: false, when: When.NotExists))
            RpcErrors.RpcErrors500.RandomIdDuplicate.ThrowRpcError();
        // Android reserves the upper four bits of message IDs.
        message.Id = (int)(await cache.StringIncrementAsync($"ephemeral:seq:{chat}") % 0x0fffffff) + 1;
        if (!await cache.StringSetAsync(Key(chat, message.Id), Encode(chat, message), Lifetime, keepTtl: false, when: When.NotExists))
            RpcErrors.RpcErrors500.RandomIdDuplicate.ThrowRpcError();
    }

    public async Task<Entry> ReadAsync(Peer chat, int id, long? author, long receiver, bool reply = false)
    {
        var key = Key(chat.PeerId, id);
        var value = await cache.StringGetAsync(key);
        if (!value.IsNullOrEmpty)
        {
            var payload = encryption.IsEnabled ? encryption.Decrypt(chat.PeerId, id, (byte[])value!) : value.ToString();
            var bytes = Convert.FromBase64String(payload);
            if (bytes.ToTObject<TEphemeralMessage>() is { FromId: TPeerUser from } message &&
                message.Id == id && message.ReceiverId == receiver && (author == null || from.UserId == author) &&
                (message.PeerId is TPeerChannel channel && chat.PeerType == PeerType.Channel && channel.ChannelId == chat.PeerId ||
                 message.PeerId is TPeerChat group && chat.PeerType == PeerType.Chat && group.ChatId == chat.PeerId))
                return new(key, value, message);
        }
        (reply ? RpcErrors.RpcErrors400.ReplyMessageIdInvalid : RpcErrors.RpcErrors400.MessageIdInvalid).ThrowRpcError();
        return null!;
    }

    public async Task ChangeAsync(long chat, Entry entry, bool delete)
    {
        // An edit must never resurrect a deleted/expired message or extend its lifetime.
        var tx = cache.CreateTransaction();
        tx.AddCondition(Condition.StringEqual(entry.Key, entry.Value));
        var write = delete ? tx.KeyDeleteAsync(entry.Key)
            : tx.StringSetAsync(entry.Key, Encode(chat, entry.Message), expiry: null, keepTtl: true, when: When.Exists);
        if (!await tx.ExecuteAsync() || !await write) RpcErrors.RpcErrors400.MessageIdInvalid.ThrowRpcError();
    }
}
