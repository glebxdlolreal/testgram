using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Messenger.Helpers;

namespace MyTelegram.Messenger.Services.Bots;

public record BotForumRoots(int Local, int Remote);

public interface IBotForumMessageRouter
{
    Task<BotForumRoots?> ResolveMessageAsync(SendMessageInput input);
}

public sealed record BotForumDialog(long BotId, long UserId, bool AsBot, bool CanManage)
{
    public long Other => AsBot ? UserId : BotId;
    public string LocalField => AsBot ? "BotRoot" : "UserRoot";
    public string RemoteField => AsBot ? "UserRoot" : "BotRoot";
    public FilterDefinition<BsonDocument> Filter => Builders<BsonDocument>.Filter.Eq("BotId", BotId) & Builders<BsonDocument>.Filter.Eq("UserId", UserId);
    public BotForumRoots Roots(BsonDocument topic) => new(topic[LocalField].ToInt32(), topic[RemoteField].ToInt32());
}

public interface IBotForumDirectory : IBotForumMessageRouter
{
    Task<BotForumDialog> GetAsync(IRequestInput input, IInputPeer peer, bool manage = false);
    Task<BsonDocument> TopicAsync(BotForumDialog dialog, int local, bool allowDeleting = false);
}

internal sealed class BotForumDirectory(IMongoDatabase db, IUserAppService users, IQueryProcessor queries, IPeerHelper peers,
    IAccessHashHelper2 hashes, IFromMessagePeerResolver contexts, IBlockCacheAppService blocks)
    : IBotForumDirectory, IBotForumMessageRouter, ITransientDependency
{
    internal const string CollectionName = "bot_forum_topics";
    internal static readonly FilterDefinitionBuilder<BsonDocument> F = Builders<BsonDocument>.Filter;

    public async Task<BotForumDialog> GetAsync(IRequestInput input, IInputPeer raw, bool manage = false)
    {
        var other = await AiMessageAccess.ResolvePeerAsync(input, raw, peers, hashes, contexts);
        if (other.PeerType != PeerType.User || other.PeerId == input.UserId) RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        var members = await users.GetListAsync([input.UserId, other.PeerId]);
        var bot = members.FirstOrDefault(u => u.Bot);
        if (bot == null || members.Count != 2 || members.Count(x => x.Bot) != 1 || members.Any(x => x.IsDeleted == true))
            RpcErrors.RpcErrors400.ChannelForumMissing.ThrowRpcError();
        var settings = await BotForumSettings.GetAsync(db, bot!.UserId);
        if (!settings.View) RpcErrors.RpcErrors400.ChannelForumMissing.ThrowRpcError();
        var asBot = bot.UserId == input.UserId;
        if (manage && !asBot && !settings.Manage) new RpcError(400, "BOT_FORUM_CREATE_FORBIDDEN").ThrowRpcError();
        if (manage && await blocks.IsBlockedAsync(other.PeerId, input.UserId)) RpcErrors.RpcErrors403.UserIsBlocked.ThrowRpcError();
        if (asBot && await queries.ProcessAsync(new GetDialogByIdQuery(DialogId.Create(input.UserId, other).Value)) == null)
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        return new(bot.UserId, asBot ? other.PeerId : input.UserId, asBot, settings.Manage);
    }

    public async Task<BsonDocument> TopicAsync(BotForumDialog dialog, int local, bool allowDeleting = false)
    {
        var topics = db.GetCollection<BsonDocument>(CollectionName);
        if (local == ForumTopicHelper.GeneralTopicId)
        {
            var id = $"{dialog.BotId}/{dialog.UserId}/general";
            var general = new BsonDocument { { "BotId", dialog.BotId }, { "UserId", dialog.UserId }, { "BotRoot", 1 }, { "UserRoot", 1 },
                { "Title", "General" }, { "IconColor", ForumTopicHelper.DefaultIconColor }, { "CreatorId", dialog.BotId }, { "Date", 0 } };
            return await topics.FindOneAndUpdateAsync(F.Eq("_id", id), new BsonDocument("$setOnInsert", general),
                new FindOneAndUpdateOptions<BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After });
        }
        var filter = dialog.Filter & F.Eq(dialog.LocalField, local);
        if (!allowDeleting) filter &= F.Ne("Deleting", true);
        return await topics.Find(filter).FirstOrDefaultAsync() ?? throw new RpcException(RpcErrors.RpcErrors400.TopicIdInvalid);
    }

    public async Task<BotForumRoots?> ResolveMessageAsync(SendMessageInput input)
    {
        if (input.ToPeer.PeerType != PeerType.User || input.InputReplyTo is not TInputReplyToMessage { ReplyToPeerId: null } reply) return null;
        var from = input.SenderUserId;
        var other = input.ToPeer.PeerId;
        var replied = await queries.ProcessAsync(new GetMessageByIdQuery(MessageId.Create(from, reply.ReplyToMsgId).Value));
        if (replied != null && (replied.ToPeerId != other || replied.ToPeerType != PeerType.User))
            RpcErrors.RpcErrors400.ReplyMessageIdInvalid.ThrowRpcError();
        // A topic creator can reply as soon as the root ID arrives, before its event is projected.
        int? savedRoot = replied?.ForumTopic == true ? replied.TopMsgId ?? (replied.MessageAction is TMessageActionTopicCreate
            ? replied.MessageId : (replied.ReplyTo as TInputReplyToMessage)?.TopMsgId) : null;
        var root = reply.TopMsgId ?? savedRoot;
        if (root == null && replied == null && (peers.IsBotUser(from) || peers.IsBotUser(other)))
        {
            var botIsCaller = peers.IsBotUser(from);
            var pair = new BotForumDialog(botIsCaller ? from : other, botIsCaller ? other : from, botIsCaller, false);
            if (await db.GetCollection<BsonDocument>(CollectionName).Find(pair.Filter & F.Eq(pair.LocalField, reply.ReplyToMsgId) & F.Ne("Deleting", true)).AnyAsync())
                root = reply.ReplyToMsgId;
        }
        if (root is null or 1) return null;
        var asBot = (await users.GetAsync(from))?.Bot == true;
        var dialog = new BotForumDialog(asBot ? from : other, asBot ? other : from, asBot, false);
        if (!(await BotForumSettings.GetAsync(db, dialog.BotId)).View) RpcErrors.RpcErrors400.TopicIdInvalid.ThrowRpcError();
        var topic = await TopicAsync(dialog, root.Value);
        if (savedRoot.HasValue && savedRoot != root) RpcErrors.RpcErrors400.ReplyMessageIdInvalid.ThrowRpcError();
        if (topic.GetValue("Closed", false).ToBoolean() && input.MessageAction is not TMessageActionTopicEdit)
            RpcErrors.RpcErrors400.TopicClosed.ThrowRpcError();
        return dialog.Roots(topic);
    }
}
