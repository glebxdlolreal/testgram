using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Bots;
using StackExchange.Redis;
using Send = MyTelegram.Schema.Ephemeral.RequestSendMessage;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Ephemeral;

/// <summary>Private command and reply delivery. See https://core.telegram.org/method/ephemeral.sendMessage</summary>
internal sealed class SendMessageHandler(IQueryProcessor queries, IPeerHelper peers, IAccessHashHelper2 hashes,
    IFromMessagePeerResolver contexts, GroupBotCommands commands, IMessageEntityService entities,
    IConnectionMultiplexer redis, IObjectMessageSender sender, IBlockCacheAppService blocks,
    IAppConfigHelper config, IMessageAppService messages) : RpcResultObjectHandler<Send, IUpdates>
{
    internal static bool Matches(string text, IUserReadModel bot, IEnumerable<IBotCommand> menu)
    {
        if (!text.StartsWith('/')) return false;
        var parts = text[1..].Split([' ', '\n', '\t', '\r'], 2)[0].Split('@');
        if (parts.Length > 2 || parts.Length == 2 && (parts[1].Length == 0 ||
            !string.Equals(bot.UserName, parts[1], StringComparison.OrdinalIgnoreCase) &&
            bot.Usernames?.Any(u => u.Active && string.Equals(u.Username, parts[1], StringComparison.OrdinalIgnoreCase)) != true))
            return false;
        return menu.OfType<TBotCommand>().Any(c => c.Ephemeral && c.Command.Equals(parts[0], StringComparison.OrdinalIgnoreCase));
    }

    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, Send obj)
    {
        if (obj.Welcome || obj.Anchor || obj.QueryId is not (null or 0) || obj.Media != null ||
            obj.ReplyMarkup != null || obj.RichMessage != null)
            RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();
        if (string.IsNullOrWhiteSpace(obj.Message)) RpcErrors.RpcErrors400.MessageEmpty.ThrowRpcError();
        if (obj.Message.Length > config.GetInt32Value("message_length_max", 4096))
            RpcErrors.RpcErrors400.MessageTooLong.ThrowRpcError();

        if (obj.Peer is TInputPeerChannelFromMessage from)
            await contexts.ResolveChannelIdAsync(input, from.Peer, from.MsgId, from.ChannelId);
        else if (obj.Peer is TInputPeerChannel or TInputPeerChat) await hashes.CheckAccessHashAsync(input, obj.Peer);
        else RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        if (obj.ReceiverId is TInputUserFromMessage cited)
            await contexts.ResolveUserIdAsync(input, cited.Peer, cited.MsgId, cited.UserId);
        else if (obj.ReceiverId is TInputUser) await hashes.CheckAccessHashAsync(input, obj.ReceiverId);
        else RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();

        var peer = peers.GetPeer(obj.Peer, input.UserId)!;
        var chat = peer.PeerId;
        var receiver = peers.GetPeer(obj.ReceiverId, input.UserId).PeerId;
        var fromBot = BotCommunication.IsBot(input.UserId);
        var botId = fromBot ? input.UserId : receiver;
        var userId = fromBot ? receiver : input.UserId;
        await commands.CheckAccessAsync(botId, userId);
        var bot = await queries.ProcessAsync(new GetUserByIdQuery(botId));
        var group = await queries.ProcessAsync(new GetChannelByIdQuery(chat));
        if (bot is not { Bot: true } || bot.IsDeleted == true || BotCommunication.IsBot(userId) ||
            group is not { Broadcast: false, IsMonoforum: false, IsDeleted: false } ||
            await blocks.IsBlockedAsync(userId, botId) || await blocks.IsBlockedAsync(botId, userId))
            RpcErrors.RpcErrors403.ChatWriteForbidden.ThrowRpcError();

        var member = await queries.ProcessAsync(new GetChannelMemberByUserIdQuery(chat, input.UserId));
        if (member is not { Left: false, Kicked: false } ||
            await queries.ProcessAsync(new GetChannelMemberByUserIdQuery(chat, receiver)) is not { Left: false, Kicked: false })
            RpcErrors.RpcErrors403.ChatWriteForbidden.ThrowRpcError();
        var admin = member!.IsAdmin || group!.CreatorId == input.UserId || group.AdminList.Any(a => a.UserId == input.UserId);
        static bool Restricted(ChatBannedRights? r) => r is { SendMessages: true } or { SendPlain: true } or { ViewMessages: true };
        if (Restricted(BannedRightsHelper.GetEffectiveBannedRights(member, CurrentDate)) || !admin && Restricted(group!.DefaultBannedRights))
            RpcErrors.RpcErrors403.ChatWriteForbidden.ThrowRpcError();

        var cache = redis.GetDatabase();
        string ReplyKey(int id) => $"ephemeral:reply:{chat}:{id}";
        TMessageReplyHeader? reply = null;
        if (obj.ReplyTo is TInputReplyToEphemeralMessage previous)
        {
            if (await cache.StringGetAsync(ReplyKey(previous.Id)) != $"{receiver}:{input.UserId}")
                RpcErrors.RpcErrors400.ReplyMessageIdInvalid.ThrowRpcError();
            reply = new TMessageReplyHeader { ReplyToEphemeral = true, ReplyToMsgId = previous.Id };
        }
        else
        {
            if (fromBot) RpcErrors.RpcErrors400.ReplyMessageIdInvalid.ThrowRpcError();
            var device = await queries.ProcessAsync(new GetDeviceByAuthKeyIdQuery(input.PermAuthKeyId));
            var lists = await commands.LoadAsync([botId], chat, userId, admin,
                BotCommandScopeHelper.BuildLanguageFallbackChain(device?.LangCode));
            if (!lists.TryGetValue(botId, out var menu) || !Matches(obj.Message, bot!, menu))
                RpcErrors.RpcErrors400.BotCommandInvalid.ThrowRpcError();
            if (obj.ReplyTo != null)
            {
                if (obj.ReplyTo is not TInputReplyToMessage { ReplyToPeerId: null, ReplyToMsgId: > 0 })
                    RpcErrors.RpcErrors400.ReplyMessageIdInvalid.ThrowRpcError();
                await messages.ValidateReplyToAsync(input.UserId, peer, obj.ReplyTo);
                var target = (TInputReplyToMessage)obj.ReplyTo;
                reply = new TMessageReplyHeader { ReplyToMsgId = target.ReplyToMsgId, ReplyToTopId = target.TopMsgId };
            }
        }

        var formatted = await entities.ProcessAsync(obj.Message, obj.Entities, peer);
        var ttl = TimeSpan.FromMinutes(15);
        if (!await cache.StringSetAsync($"ephemeral:sent:{input.UserId}:{obj.RandomId}", 1, ttl, keepTtl: false, when: When.NotExists))
            RpcErrors.RpcErrors500.RandomIdDuplicate.ThrowRpcError();
        // Android reserves the upper four bits of a message id. No message content is kept in Redis.
        var id = (int)(await cache.StringIncrementAsync($"ephemeral:seq:{chat}") % 0x0fffffff) + 1;
        await cache.StringSetAsync(ReplyKey(id), $"{input.UserId}:{receiver}", ttl);
        var now = CurrentDate;
        TUpdates Deliver(bool outgoing) => new()
        {
            Date = now, Seq = 0, Users = [], Chats = [],
            Updates = [new TUpdateNewEphemeralMessage { Message = new TEphemeralMessage
            {
                Id = id, Date = now, FromId = new TPeerUser { UserId = input.UserId }, PeerId = peer.ToPeer(),
                ReceiverId = receiver, Message = obj.Message, Out = outgoing, Noforwards = true,
                Entities = formatted.Entities, ReplyTo = reply, TopMsgId = reply?.ReplyToTopId
            }}]
        };
        // Never send to the group peer or write to the ordinary message history.
        await sender.PushMessageToPeerAsync(new Peer(PeerType.User, receiver), Deliver(false));
        await sender.PushMessageToPeerAsync(new Peer(PeerType.User, input.UserId), Deliver(true), input.PermAuthKeyId);
        var result = Deliver(true);
        result.Updates.Insert(0, new TUpdateMessageID { Id = id, RandomId = obj.RandomId });
        return result;
    }
}
