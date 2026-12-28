using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using Send = MyTelegram.Schema.Ephemeral.RequestSendMessage;

namespace MyTelegram.Messenger.Services.Bots;

public interface IEphemeralForwardSource
{
    Task<IReadOnlyCollection<IMessageReadModel>> GetAsync(IRequestInput input, IInputPeer source, IReadOnlyList<int> ids);
}

internal sealed partial class EphemeralService(IQueryProcessor queries, IPeerHelper peers, IAccessHashHelper2 hashes,
    IFromMessagePeerResolver contexts, GroupBotCommands commands, IMessageEntityService entities,
    EphemeralStore store, IObjectMessageSender sender, IBlockCacheAppService blocks,
    IAppConfigHelper config, IMessageAppService messages, IMongoDatabase database, IMediaHelper mediaHelper,
    IRichMessageService rich, IPremiumLimitGuard limits, IBotUpdatesSender botUpdates, ILogger<EphemeralService> logger,
    IWebViewSessionStore? webViews = null)
    : IEphemeralForwardSource, ITransientDependency
{
    public async Task<IReadOnlyCollection<IMessageReadModel>> GetAsync(IRequestInput input, IInputPeer source, IReadOnlyList<int> ids)
    {
        var peer = await PeerAsync(input, source);
        var originals = await store.ReadForForwardAsync(peer, input.UserId, ids);
        var result = new List<IMessageReadModel>(originals.Length);
        foreach (var original in originals)
        {
            var content = original.RichMessage is TRichMessage body ? await rich.StoreAsync(input, body) : null;
            var type = original.Media == null ? MessageType.Text : mediaHelper.GeMessageType(original.Media);
            result.Add(MessageReadModel.FromEphemeral(peer, original, type, content));
        }
        return result;
    }

    private static int Now => DateTime.UtcNow.ToTimestamp();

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

    private async Task<Peer> PeerAsync(IRequestInput input, IInputPeer? target)
    {
        if (target is TInputPeerChannelFromMessage from)
            await contexts.ResolveChannelIdAsync(input, from.Peer, from.MsgId, from.ChannelId);
        else if (target is TInputPeerChannel or TInputPeerChat) await hashes.CheckAccessHashAsync(input, target);
        else RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        return peers.GetPeer(target, input.UserId)!;
    }

    private async Task<long> ReceiverAsync(IRequestInput input, IInputUser recipient)
    {
        if (recipient is TInputUserFromMessage cited)
            await contexts.ResolveUserIdAsync(input, cited.Peer, cited.MsgId, cited.UserId);
        else if (recipient is TInputUser) await hashes.CheckAccessHashAsync(input, recipient);
        else RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();

        return peers.GetPeer(recipient, input.UserId).PeerId;
    }

    private async Task<(bool Admin, IUserReadModel Bot, ChatBannedRights?[] Rights)> CheckAsync(
        IRequestInput input, long chat, long receiver, bool hasMedia)
    {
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
        ChatBannedRights?[] rights = [BannedRightsHelper.GetEffectiveBannedRights(member, Now), admin ? null : group!.DefaultBannedRights];
        foreach (var r in rights)
            if (r != null && (r.ViewMessages || r.SendMessages || (hasMedia ? r.SendMedia : r.SendPlain)))
                RpcErrors.RpcErrors403.ChatWriteForbidden.ThrowRpcError();
        return (admin, bot!, rights);
    }

    public async Task<IUpdates> SendAsync(IRequestInput input, Send obj)
    {
        if (obj.Welcome) return await AddWelcomeAsync(input, obj);
        var receiver = await ReceiverAsync(input, obj.ReceiverId);
        var fromBot = BotCommunication.IsBot(input.UserId);
        BsonDocument? callback = null;
        if (obj.QueryId is not (null or 0))
        {
            var pending = new BsonDocument
            {
                ["query_id"] = obj.QueryId.Value, ["bot_id"] = input.UserId,
                ["user_id"] = receiver, ["responded_at"] = 0,
                ["created_at"] = new BsonDocument("$gte", Now - 30)
            };
            if (fromBot)
                callback = await database.GetCollection<BsonDocument>("pending_callback_queries").Find(pending).FirstOrDefaultAsync();
            if (callback == null) RpcErrors.RpcErrors400.QueryIdInvalid.ThrowRpcError();
        }
        // A bot may omit the peer only when a server-issued callback supplies the chat.
        var peer = obj.Peer == null && callback != null
            ? peers.GetPeer(callback["peer_id"].ToInt64()) : await PeerAsync(input, obj.Peer);
        var chat = peer.PeerId;
        if (callback != null && callback["peer_id"].ToInt64() != chat)
            RpcErrors.RpcErrors400.QueryIdInvalid.ThrowRpcError();
        int? anchor = null;
        if (obj.Anchor)
        {
            if (callback == null || callback.GetValue("ephemeral", false).ToBoolean() ||
                callback["msg_id"].ToInt32() <= 0)
                RpcErrors.RpcErrors400.QueryIdInvalid.ThrowRpcError();
            anchor = callback!["msg_id"].ToInt32();
        }
        var (admin, bot, rights) = await CheckAsync(input, chat, receiver, obj.Media != null);
        var botId = fromBot ? input.UserId : receiver;
        var userId = fromBot ? receiver : input.UserId;
        TMessageReplyHeader? reply = null;
        if (obj.ReplyTo is TInputReplyToEphemeralMessage previous)
        {
            await store.ReadAsync(peer, previous.Id, receiver, input.UserId, reply: true);
            reply = new TMessageReplyHeader { ReplyToEphemeral = true, ReplyToMsgId = previous.Id };
        }
        else
        {
            if (fromBot && obj.QueryId is null or 0) RpcErrors.RpcErrors400.ReplyMessageIdInvalid.ThrowRpcError();
            if (!fromBot)
            {
                var device = await queries.ProcessAsync(new GetDeviceByAuthKeyIdQuery(input.PermAuthKeyId));
                var lists = await commands.LoadAsync([botId], chat, userId, admin,
                    BotCommandScopeHelper.BuildLanguageFallbackChain(device?.LangCode));
                if (!lists.TryGetValue(botId, out var menu) || !Matches(obj.Message, bot, menu))
                    RpcErrors.RpcErrors400.BotCommandInvalid.ThrowRpcError();
            }
            if (obj.ReplyTo != null)
            {
                if (obj.ReplyTo is not TInputReplyToMessage { ReplyToPeerId: null, ReplyToMsgId: > 0 })
                    RpcErrors.RpcErrors400.ReplyMessageIdInvalid.ThrowRpcError();
                await messages.ValidateReplyToAsync(input.UserId, peer, obj.ReplyTo);
                var target = (TInputReplyToMessage)obj.ReplyTo;
                reply = new TMessageReplyHeader { ReplyToMsgId = target.ReplyToMsgId, ReplyToTopId = target.TopMsgId };
            }
        }

        var message = new TEphemeralMessage
        {
            Date = Now, FromId = new TPeerUser { UserId = input.UserId }, PeerId = peer.ToPeer(),
            ReceiverId = receiver, Message = obj.Message, Noforwards = !fromBot || obj.Noforwards, InvertMedia = obj.InvertMedia,
            ChatInstance = long.Parse(WebAppInitDataBuilder.ComputeChatInstance(botId, peer,
                webViews == null ? null : await webViews.GetBotTokenAsync(botId)), System.Globalization.CultureInfo.InvariantCulture),
            AnchorMsgId = anchor, ReplyTo = reply, TopMsgId = reply?.ReplyToTopId
        };
        await ApplyAsync(input, peer, message, obj.Message, obj.Entities, obj.Media, obj.ReplyMarkup, obj.RichMessage, rights);
        await store.CreateAsync(chat, input.UserId, obj.RandomId, message);
        return await DeliverAsync(input, message, obj.RandomId);
    }

    private async Task ApplyAsync(IRequestInput input, Peer peer, TEphemeralMessage message, string? text,
        TVector<IMessageEntity>? formatted, IInputMedia? media, IReplyMarkup? markup, IInputRichMessage? richMessage,
        ChatBannedRights?[] rights)
    {
        if (markup != null)
        {
            if (!BotCommunication.IsBot(input.UserId) || markup is not TReplyInlineMarkup inline ||
                inline.Rows.SelectMany(r => r.Buttons).Any(b => b.Type is TInlineButtonTypeCallback callback &&
                    (callback.RequiresPassword || callback.Data.Length is < 1 or > 64)))
                new RpcError(400, "REPLY_MARKUP_INVALID").ThrowRpcError();
            message.ReplyMarkup = markup;
        }

        if (richMessage != null)
        {
            var resolved = await rich.ResolveAsync(input, richMessage);
            await rich.StoreAsync(input, resolved);
            message.RichMessage = resolved;
            // The 228 input supports rich content, but its output constructor only has text.
            if (string.IsNullOrEmpty(text))
                text = string.Join("\n", resolved.Blocks.Select(b => RichMarkup.VisibleText(RichMarkup.BlockHtml(b))));
        }
        else if (text != null)
        {
            message.RichMessage = null;
        }
        if (text != null || formatted != null)
        {
            message.Message = text ?? message.Message;
            if (message.Message.Length > config.GetInt32Value("message_length_max", 4096))
                RpcErrors.RpcErrors400.MessageTooLong.ThrowRpcError();
            message.Entities = (await entities.ProcessAsync(message.Message, formatted, peer)).Entities;
        }
        if (media is TInputMediaEmpty) message.Media = null;
        else if (media != null)
        {
            await limits.EnsureUploadPartsAsync(input.UserId, media);
            message.Media = media is TInputMediaContact or TInputMediaGeoPoint or TInputMediaVenue
                ? await mediaHelper.SaveMediaAsync(media, input.UserId)
                : await PollMediaResolver.ResolveAsync(input, media, mediaHelper, hashes);
            if (message.Media == null) RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();
            foreach (var r in rights.OfType<ChatBannedRights>())
                Services.Impl.MessageAppService.GetMediaBannedRightsError(message.Media!, r)?.ThrowRpcError();
        }
        if (string.IsNullOrWhiteSpace(message.Message) && message.Media == null && message.RichMessage == null)
            RpcErrors.RpcErrors400.MessageEmpty.ThrowRpcError();
    }

    private async Task<IUpdates> DeliverAsync(IRequestInput input, TEphemeralMessage message, long? randomId)
    {
        TUpdates Updates(TEphemeralMessage body) => new()
        {
            Date = Now, Seq = 0, Chats = [], Users = [],
            Updates = [randomId.HasValue ? new TUpdateNewEphemeralMessage { Message = body }
                : new TUpdateEditEphemeralMessage { Message = body }]
        };
        message.Out = false;
        await sender.PushMessageToPeerAsync(message.ReceiverId.ToUserPeer(), Updates(message));
        var outgoing = message.ToBytes().ToTObject<TEphemeralMessage>()!;
        outgoing.Out = true;
        outgoing.AnchorMsgId = null;
        await sender.PushMessageToPeerAsync(input.UserId.ToUserPeer(), Updates(outgoing), input.PermAuthKeyId);
        var result = Updates(outgoing);
        if (randomId.HasValue)
            result.Updates.Insert(0, new TUpdateMessageID { Id = message.Id, RandomId = randomId.Value });
        return result;
    }

    public async Task<IUpdates> EditAsync(IRequestInput input, Schema.Ephemeral.RequestEditMessage obj)
    {
        if (obj.Welcome) return await EditWelcomeAsync(input, obj);
        var receiver = await ReceiverAsync(input, obj.ReceiverId);
        var peer = obj.Peer != null ? await PeerAsync(input, obj.Peer)
            : peers.GetPeer(await store.ResolveChatAsync(input.UserId, receiver, obj.Id));
        var entry = await store.ReadAsync(peer, obj.Id, input.UserId, receiver);
        var hasMedia = obj.Media == null ? entry.Message.Media != null : obj.Media is not TInputMediaEmpty;
        var (_, _, rights) = await CheckAsync(input, peer.PeerId, receiver, hasMedia);
        var before = entry.Message.ToBytes()!;
        if (input.Layer >= 229) entry.Message.InvertMedia = obj.InvertMedia;
        await ApplyAsync(input, peer, entry.Message, obj.Message, obj.Entities, obj.Media, obj.ReplyMarkup, obj.RichMessage, rights);
        if (before.AsSpan().SequenceEqual(entry.Message.ToBytes())) new RpcError(400, "MESSAGE_NOT_MODIFIED").ThrowRpcError();
        await store.ChangeAsync(peer.PeerId, entry, false);
        return await DeliverAsync(input, entry.Message, null);
    }

    public async Task<IBool> DeleteAsync(IRequestInput input, Schema.Ephemeral.RequestDeleteMessage obj)
    {
        var receiver = await ReceiverAsync(input, obj.ReceiverId);
        var peer = obj.Peer != null ? await PeerAsync(input, obj.Peer)
            : peers.GetPeer(await store.ResolveChatAsync(input.UserId, receiver, obj.Id));
        var entry = await store.ReadAsync(peer, obj.Id, input.UserId, receiver);
        await store.ChangeAsync(peer.PeerId, entry, true);
        var updates = new TUpdates
        {
            Chats = [], Users = [], Seq = 0, Date = Now,
            Updates = [new TUpdateDeleteEphemeralMessages { Peer = peer.ToPeer(), Ids = [obj.Id] }]
        };
        await sender.PushMessageToPeerAsync(receiver.ToUserPeer(), updates);
        await sender.PushMessageToPeerAsync(input.UserId.ToUserPeer(), updates, input.PermAuthKeyId);
        return new TBoolTrue();
    }

    public async Task<IReportResult> ReportAsync(IRequestInput input, Schema.Ephemeral.RequestReportMessage obj)
    {
        var peer = await PeerAsync(input, obj.Peer);
        var entry = await store.ReadAsync(peer, obj.Id, null, input.UserId);
        return await ReportHandler.ReportAsync(database, input, peer, [obj.Id], obj.Option, obj.Message,
            (entry.Message.FromId as TPeerUser)?.UserId ?? peer.PeerId);
    }

    public async Task<IBotCallbackAnswer> CallbackAsync(IRequestInput input, Schema.Ephemeral.RequestGetCallbackAnswer obj)
    {
        var peer = await PeerAsync(input, obj.Peer);
        var entry = await store.ReadAsync(peer, obj.Id, null, input.UserId);
        var message = entry.Message;
        var bot = (message.FromId as TPeerUser)?.UserId ?? 0;
        var data = obj.Data.GetValueOrDefault();
        if (!BotCommunication.IsBot(bot) || data.Length is < 1 or > 64 ||
            message.ReplyMarkup is not TReplyInlineMarkup markup ||
            !markup.Rows.SelectMany(r => r.Buttons).Any(b => b.Type is TInlineButtonTypeCallback { RequiresPassword: false } cb &&
                cb.Data.Span.SequenceEqual(data.Span)))
            new RpcError(400, "DATA_INVALID").ThrowRpcError();
        await CheckAsync(input, peer.PeerId, bot, false);
        message.Out = true;
        var queryId = Random.Shared.NextInt64(1, long.MaxValue);
        var update = new TUpdateEphemeralBotCallbackQuery
        {
            QueryId = queryId, UserId = input.UserId, Peer = peer.ToPeer(), ChatInstance = message.ChatInstance,
            MsgId = obj.Id, Data = data, Message = message
        };
        return await GetBotCallbackAnswerHandler.SendCallbackAsync(botUpdates, logger, input.UserId, peer,
            obj.Id, bot, queryId, update);
    }
}
