using System.Security.Cryptography;
using JsonSerializer = System.Text.Json.JsonSerializer;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Shared;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.PaidMessages;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Services.Bots;

public interface IGuestChatDispatcher
{
    Task DispatchAsync(MessageItem item);
}

public sealed class GuestChatService(IMongoDatabase database, IConnectionMultiplexer redis, IBotUpdatesSender updates,
    ITopPeerUsageRecorder ratings, IPrivateChatNoForwardsService protection, IChannelAppService channels,
    IQueryProcessor queries, IMessageEncryptionHelper encryption, IBlockCacheAppService blocks,
    IPaidMessagesPolicyService paid, IInlineBotMessageStore inline) : IGuestChatDispatcher, ITransientDependency
{
    internal sealed record Invocation(long User, PeerType Type, long Target, int MessageId);

    internal static IEnumerable<string> Mentions(string text, TVector<IMessageEntity> entities) => entities
        .OfType<TMessageEntityMention>().Where(entity => entity.Offset >= 0 && entity.Length is >= 2 and <= 33 &&
            entity.Offset <= text.Length - entity.Length && text[entity.Offset] == '@')
        .Select(entity => text.Substring(entity.Offset + 1, entity.Length - 1).ToLowerInvariant())
        .Where(name => name.All(character => char.IsAsciiLetterOrDigit(character) || character == '_')).Distinct();

    private async Task<bool> AllowedAsync(long user, Peer peer)
    {
        if (peer.PeerType == PeerType.User)
            return !await protection.IsProtectedAsync(user, peer.PeerId) && !await blocks.IsBlockedAsync(user, peer.PeerId) &&
                !await blocks.IsBlockedAsync(peer.PeerId, user) && await paid.GetRequiredStarsToSendAsync(user, peer.PeerId) is not > 0;
        if (peer.PeerType != PeerType.Channel) return false;
        var channel = await channels.GetAsync((long?)peer.PeerId);
        if (channel is not { Broadcast: false, IsDeleted: false, NoForwards: false, IsMonoforum: false } || channel.SendPaidMessagesStars > 0) return false;
        if (channel.CreatorId == user) return true;
        var member = await queries.ProcessAsync(new GetChannelMemberByUserIdQuery(peer.PeerId, user));
        if (member is not { Kicked: false, Left: false }) return false;
        static bool Restricted(ChatBannedRights? rights) => rights is { SendInline: true } or { SendMessages: true } or { SendPlain: true } or { ViewMessages: true };
        return member.IsAdmin || !Restricted(channel.DefaultBannedRights) &&
            !Restricted(Helpers.BannedRightsHelper.GetEffectiveBannedRights(member, DateTime.UtcNow.ToTimestamp()));
    }

    public async Task DispatchAsync(MessageItem item)
    {
        if ((item.GuestInlineId ?? item.BotInlineId) is int inlineId)
        {
            await inline.UpdateMessageIdAsync(inlineId, item.MessageId);
            return;
        }
        if (item.Entities == null || !item.Entities.Any(entity => entity is TMessageEntityMention) || item.NoForwards || item.TtlPeriod.HasValue ||
            item.MessageAction != null || item.MessageSubType != MessageSubType.Normal || item.Post || item.SendAs != null ||
            item.ViaBotId.HasValue || item.ViaBusinessBotId.HasValue || item.IsBusinessAutoReply || item.PaidMessageStars > 0 ||
            BotCommunication.IsBot(item.SenderUserId) || item.SenderPeer.PeerId != item.SenderUserId) return;
        var text = string.IsNullOrEmpty(item.Message) && item.EncryptedData is { Length: > 0 } data
            ? encryption.Decrypt(item.OwnerPeer.PeerId, item.MessageId, data) : item.Message;
        var names = Mentions(text, item.Entities).ToArray();
        if (names.Length == 0) return;
        var filter = Builders<BsonDocument>.Filter;
        var rows = await database.GetCollection<BsonDocument>("botfather-bot-state")
            .Find(filter.In("Username", names) & filter.Eq("Guestchat", true))
            .Project(Builders<BsonDocument>.Projection.Include("Username").Include("BotUserId").Include("OwnerId").Include("AccessUsers").Include("AccessRestricted")).ToListAsync();
        if (rows.Count == 0 || !await AllowedAsync(item.SenderUserId, item.ToPeer)) return;
        var cache = redis.GetDatabase();
        var invocation = JsonSerializer.Serialize(new Invocation(item.SenderUserId, item.ToPeer.PeerType, item.ToPeer.PeerId, item.MessageId));
        var message = new TMessage { Id = item.MessageId, FromId = item.SenderPeer.ToPeer(), PeerId = item.ToPeer.ToPeer(),
            Date = item.Date, Message = text, Entities = item.Entities };
        TVector<IMessage>? references = null;
        if (item.InputReplyTo is TInputReplyToMessage { ReplyToPeerId: null, ReplyToMsgId: > 0 } reply)
        {
            var original = await queries.ProcessAsync(new GetMessageByIdQuery(MessageId.Create(item.OwnerPeer.PeerId, reply.ReplyToMsgId).Value));
            if (original is { NoForwards: false, MessageAction: null, SendAs: null, TtlPeriod: null } &&
                original.ToPeerId == item.ToPeer.PeerId && original.ToPeerType == item.ToPeer.PeerType && original.SenderUserId == item.SenderUserId)
            {
                var context = string.IsNullOrEmpty(original.Message) && original.EncryptedData is { Length: > 0 } payload
                    ? encryption.Decrypt(original.OwnerPeerId, original.MessageId, payload) : original.Message;
                references = [new TMessage { Id = original.MessageId, FromId = message.FromId, PeerId = message.PeerId, Date = original.Date, Message = context }];
                message.ReplyTo = new TMessageReplyHeader { ReplyToMsgId = original.MessageId };
            }
        }
        foreach (var row in rows.Where(row => BotCommunication.Allows(row, item.SenderUserId)).OrderBy(row => Array.IndexOf(names, row["Username"].AsString)).Take(3))
        {
            var bot = row["BotUserId"].ToInt64();
            if (bot == item.ToPeer.PeerId || await blocks.IsBlockedAsync(item.SenderUserId, bot)) continue;
            var query = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8));
            if (!await cache.StringSetAsync($"guest:seen:{item.OwnerPeer.PeerId}:{item.MessageId}:{bot}", query,
                    TimeSpan.FromMinutes(5), when: When.NotExists)) continue;
            await cache.StringSetAsync($"guest:query:{bot}:{query}", invocation, TimeSpan.FromMinutes(1));
            await updates.PushUpdateToBotAsync(bot, new TUpdateBotGuestChatQuery { QueryId = query, Message = message, ReferenceMessages = references });
            await ratings.RecordAsync(item.SenderUserId, TopPeerCategory.BotsGuestChat, PeerType.User, bot);
        }
    }

    internal async Task<Invocation> ConsumeAsync(long bot, long query)
    {
        var raw = await redis.GetDatabase().StringGetDeleteAsync($"guest:query:{bot}:{query}");
        var request = raw.IsNull ? null : JsonSerializer.Deserialize<Invocation>(raw.ToString());
        if (request == null || !await database.GetCollection<BsonDocument>("botfather-bot-state")
                .Find(new BsonDocument { { "BotUserId", bot }, { "Guestchat", true } }).AnyAsync() ||
            !await AllowedAsync(request.User, new Peer(request.Type, request.Target)) || await blocks.IsBlockedAsync(request.User, bot))
            RpcErrors.RpcErrors400.QueryIdInvalid.ThrowRpcError();
        await BotCommunication.CheckAccessAsync(database, bot, request!.User);
        var owner = request!.Type == PeerType.Channel ? request.Target : request.User;
        var source = await queries.ProcessAsync(new GetMessageByIdQuery(MessageId.Create(owner, request.MessageId).Value));
        if (source == null || source.NoForwards || source.SenderUserId != request.User || source.ToPeerId != request.Target || source.EditDate.HasValue)
            RpcErrors.RpcErrors400.QueryIdInvalid.ThrowRpcError();
        return request;
    }
}
