using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Mentions;

namespace MyTelegram.Messenger.Services.Bots;

public interface IBotForumService
{
    Task<IUpdates> CreateAsync(IRequestInput input, RequestCreateForumTopic request);
    Task<IUpdates> EditAsync(IRequestInput input, RequestEditForumTopic request);
    Task<IForumTopics> GetAsync(IRequestInput input, IInputPeer peer, IList<int>? ids, string? search, int offsetDate, int offsetTopic, int limit, long? icon = null, bool? closed = null);
    Task<IAffectedHistory> DeleteAsync(IRequestInput input, RequestDeleteTopicHistory request);
}

internal sealed class BotForumService(IMongoDatabase db, IBotForumDirectory directory, IIdGenerator ids, IMessageAppService messages,
    IQueryProcessor queries, IUserConverterService users, IMessageConverterService converter, IDraftConverterService drafts,
    ICommandBus commands, IMentionCleanupService mentions, IPtsHelper pts) : IBotForumService, ITransientDependency
{
    private IMongoCollection<BsonDocument> Topics => db.GetCollection<BsonDocument>(BotForumDirectory.CollectionName);
    private static readonly FilterDefinitionBuilder<BsonDocument> F = Builders<BsonDocument>.Filter;
    private static int Now => DateTime.UtcNow.ToTimestamp();

    public async Task<IUpdates> CreateAsync(IRequestInput input, RequestCreateForumTopic request)
    {
        var dialog = await directory.GetAsync(input, request.Peer, true);
        if (!request.TitleMissing || !string.IsNullOrEmpty(request.Title)) ValidateTitle(request.Title);
        if (request.SendAs != null) RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        var key = $"{dialog.BotId}/{dialog.UserId}/{input.UserId}/{request.RandomId}";
        var existing = await Topics.Find(F.Eq("_id", key)).FirstOrDefaultAsync();
        if (existing == null)
        {
            var data = new BsonDocument { { "BotId", dialog.BotId }, { "UserId", dialog.UserId }, { "BotRoot", await NextRootAsync(dialog.BotId) },
                { "UserRoot", await NextRootAsync(dialog.UserId) }, { "Title", request.Title }, { "TitleMissing", request.TitleMissing },
                { "IconColor", request.IconColor ?? ForumTopicHelper.DefaultIconColor }, { "IconEmojiId", request.IconEmojiId ?? 0 },
                { "CreatorId", input.UserId }, { "Date", Now } };
            existing = await Topics.FindOneAndUpdateAsync(F.Eq("_id", key), new BsonDocument("$setOnInsert", data),
                new FindOneAndUpdateOptions<BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After });
        }
        var roots = dialog.Roots(existing);
        if (!existing.GetValue("Published", false).ToBoolean() && !existing.GetValue("Deleting", false).ToBoolean())
        {
            var create = new TMessageActionTopicCreate { Title = existing["Title"].AsString, TitleMissing = existing["TitleMissing"].ToBoolean(),
                IconColor = existing["IconColor"].ToInt32(), IconEmojiId = Icon(existing) };
            await SendServiceAsync(input, dialog, roots, create, request.RandomId);
            await Topics.UpdateOneAsync(F.Eq("_id", key), Builders<BsonDocument>.Update.Set("Published", true));
        }
        return Updates(new TUpdateMessageID { RandomId = request.RandomId, Id = roots.Local });
    }

    private async Task<int> NextRootAsync(long owner)
    {
        var id = await ids.NextIdAsync(IdType.MessageId, owner);
        return id == 1 ? await ids.NextIdAsync(IdType.MessageId, owner) : id;
    }

    public async Task<IUpdates> EditAsync(IRequestInput input, RequestEditForumTopic request)
    {
        var dialog = await directory.GetAsync(input, request.Peer, true);
        var topic = await directory.TopicAsync(dialog, request.TopicId);
        if (request.Title != null) ValidateTitle(request.Title);
        if (request.Hidden.HasValue && request.TopicId != 1) RpcErrors.RpcErrors400.TopicIdInvalid.ThrowRpcError();
        var changes = new BsonDocument();
        if (request.Title != null) { changes["Title"] = request.Title; changes["TitleMissing"] = false; }
        if (request.IconEmojiId.HasValue) changes["IconEmojiId"] = request.IconEmojiId.Value;
        if (request.Closed.HasValue) changes["Closed"] = request.Closed.Value;
        if (request.Hidden.HasValue) changes["Hidden"] = request.Hidden.Value;
        if (!changes.Any(e => !topic.GetValue(e.Name, BsonNull.Value).Equals(e.Value))) RpcErrors.RpcErrors400.TopicNotModified.ThrowRpcError();
        var update = await Topics.UpdateOneAsync(F.Eq("_id", topic["_id"]) & F.Ne("Deleting", true), new BsonDocument("$set", changes));
        if (update.MatchedCount == 0) RpcErrors.RpcErrors400.TopicIdInvalid.ThrowRpcError();
        await SendServiceAsync(input, dialog, dialog.Roots(topic), new TMessageActionTopicEdit { Title = request.Title,
            IconEmojiId = request.IconEmojiId, Closed = request.Closed, Hidden = request.Hidden }, input.ReqMsgId);
        return Updates();
    }

    private Task SendServiceAsync(IRequestInput input, BotForumDialog dialog, BotForumRoots roots, IMessageAction action, long random)
    {
        var create = action is TMessageActionTopicCreate;
        return messages.SendMessageAsync([new SendMessageInput(input.ToRequestInfo() with { ReqMsgId = 0 }, input.UserId,
            dialog.Other.ToUserPeer(), string.Empty, random, sendMessageType: SendMessageType.MessageService, messageType: MessageType.Text,
            messageAction: action, messageId: create ? roots.Local : null, topMsgId: roots.Local,
            inputReplyTo: create || roots.Local == 1 ? null : new TInputReplyToMessage { ReplyToMsgId = roots.Local, TopMsgId = roots.Local })
            { BotForumRoots = roots }]);
    }

    public async Task<IForumTopics> GetAsync(IRequestInput input, IInputPeer peer, IList<int>? ids, string? search, int offsetDate, int offsetTopic, int limit, long? icon = null, bool? closed = null)
    {
        var dialog = await directory.GetAsync(input, peer);
        await directory.TopicAsync(dialog, 1);
        var filter = dialog.Filter & F.Ne("Deleting", true) & (F.Eq("Published", true) | F.Eq(dialog.LocalField, 1));
        if (ids != null) filter &= F.In(dialog.LocalField, ids);
        if (icon.HasValue) filter &= F.Eq("IconEmojiId", icon.Value);
        if (closed.HasValue) filter &= closed.Value ? F.Eq("Closed", true) : F.Ne("Closed", true);
        if (!string.IsNullOrWhiteSpace(search)) filter &= F.Regex("Title", new BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(search), "i"));
        var count = await Topics.CountDocumentsAsync(filter);
        if (ids == null && offsetTopic > 0) filter &= F.Lt("Date", offsetDate) | (F.Eq("Date", offsetDate) & F.Lt(dialog.LocalField, offsetTopic));
        var rows = await Topics.Find(filter).Sort(Builders<BsonDocument>.Sort.Descending("Date").Descending(dialog.LocalField))
            .Limit(Math.Clamp(ids?.Count ?? limit, 1, 100)).ToListAsync();
        var byId = rows.ToDictionary(d => d[dialog.LocalField].ToInt32());
        var result = new TForumTopics { Count = (int)count, OrderByCreateDate = true, Topics = [], Messages = [], Chats = [], Users = [], Pts = await PtsAsync(input.UserId) };
        if (rows.Count == 0) return result;
        // Both mailbox owner and dialog peer are required, including for the General topic.
        var group = await db.GetCollection<BsonDocument>("eventflow-messagereadmodel").Aggregate()
            .Match(F.Eq("OwnerPeerId", input.UserId) & F.Eq("ToPeerId", dialog.Other) & F.Eq("ToPeerType", (int)PeerType.User))
            .AppendStage<BsonDocument>(new BsonDocument("$project",new BsonDocument { { "Root", new BsonDocument("$ifNull", new BsonArray { "$TopMsgId", 1 }) }, { "MessageId", 1 } }))
            .Match(F.In("Root", byId.Keys)).Group(new BsonDocument { { "_id", "$Root" }, { "Top", new BsonDocument("$max", "$MessageId") } }).ToListAsync();
        var tops = group.ToDictionary(x => x["_id"].ToInt32(), x => x["Top"].ToInt32());
        var models = await queries.ProcessAsync(new GetMessagesByOwnerAndMessageIdListQuery(input.UserId, tops.Values.ToList()));
        result.Messages = new(converter.ToMessageList(input.UserId, models, [], [], []));
        var related = messages.GetExtraPeerIds(models);
        result.Users = new((await users.GetUserListAsync(input, (related.Item1 ?? []).Concat([dialog.BotId, dialog.UserId]).Distinct().ToList())).Cast<IUser>());
        var topicDrafts = await queries.ProcessAsync(new GetDraftListByPeerQuery(input.UserId, PeerType.User, dialog.Other));
        var byRoot = topicDrafts.Where(d => d.Draft?.TopMsgId > 0).ToDictionary(d => d.Draft!.TopMsgId!.Value);
        var state = await queries.ProcessAsync(new GetDialogByIdQuery(DialogId.Create(input.UserId, dialog.Other.ToUserPeer()).Value));
        foreach (var id in ids?.Distinct().Where(byId.ContainsKey) ?? rows.Select(d => d[dialog.LocalField].ToInt32()))
        {
            var row = byId[id];
            result.Topics.Add(new TForumTopic { Id = id, TopMessage = tops.GetValueOrDefault(id, id == 1 ? 0 : id), Peer = new TPeerUser { UserId = dialog.Other },
                Title = row["Title"].AsString, IconColor = row["IconColor"].ToInt32(), IconEmojiId = Icon(row), Date = row["Date"].ToInt32(),
                TitleMissing = row.GetValue("TitleMissing", false).ToBoolean(), Closed = row.GetValue("Closed", false).ToBoolean(), Hidden = row.GetValue("Hidden", false).ToBoolean(),
                FromId = new TPeerUser { UserId = row["CreatorId"].ToInt64() }, My = input.UserId == row["CreatorId"].ToInt64(), NotifySettings = new TPeerNotifySettings(),
                ReadInboxMaxId = state?.ReadInboxMaxId ?? 0, ReadOutboxMaxId = state?.ReadOutboxMaxId ?? 0,
                Draft = byRoot.TryGetValue(id, out var draft) ? drafts.ToDraftMessage(draft) : null });
        }
        return result;
    }

    public async Task<IAffectedHistory> DeleteAsync(IRequestInput input, RequestDeleteTopicHistory request)
    {
        var dialog = await directory.GetAsync(input, request.Peer, true);
        if (request.TopMsgId <= 1) RpcErrors.RpcErrors400.TopicIdInvalid.ThrowRpcError();
        var topic = await directory.TopicAsync(dialog, request.TopMsgId, true);
        await Topics.UpdateOneAsync(F.Eq("_id", topic["_id"]), Builders<BsonDocument>.Update.Set("Deleting", true));
        var rows = await db.GetCollection<BsonDocument>("eventflow-messagereadmodel").Find(F.Eq("OwnerPeerId", input.UserId) & F.Eq("ToPeerId", dialog.Other) &
            F.Eq("ToPeerType", (int)PeerType.User) & (F.Eq("TopMsgId", request.TopMsgId) | F.Eq("MessageId", request.TopMsgId)))
            .SortByDescending(r => r["MessageId"]).Limit(101).Project(Builders<BsonDocument>.Projection.Include("MessageId")).ToListAsync();
        var own = rows.Take(100).Select(r => r["MessageId"].ToInt32()).ToList();
        var items = await queries.ProcessAsync(new GetMessageItemListToBeDeletedQuery(input.UserId, own, true));
        if (items.Count == 0) return new TAffectedHistory { Pts = await PtsAsync(input.UserId) };
        var other = items.Where(x => x.OwnerUserId == dialog.Other).Select(x => x.MessageId).ToList();
        var nextOwn = await queries.ProcessAsync(new GetTopMessageIdQuery(input.UserId, own, dialog.Other));
        var nextOther = await queries.ProcessAsync(new GetTopMessageIdQuery(dialog.Other, other, input.UserId));
        foreach (var owner in items.GroupBy(i => i.OwnerUserId))
            await mentions.OnMessagesDeletedAsync(await queries.ProcessAsync(new GetMessagesByOwnerAndMessageIdListQuery(owner.Key, owner.Select(i => i.MessageId).ToList())));
        await commands.PublishAsync(new StartDeleteMessagesCommand(TempId.New, input.ToRequestInfo() with { TopicHistoryOffset = rows.Count > 100 ? 1 : 0 },
            items, true, true, nextOwn, nextOther, false, false));
        return null!; // DeleteMessagesEventHandler returns the affected history with the actual mailbox PTS.
    }

    private async Task<int> PtsAsync(long user) => (await pts.GetPtsForUserAsync(user))?.Pts ?? pts.GetCachedPts(user);
    private static long? Icon(BsonDocument data)
    {
        var id = data.GetValue("IconEmojiId", 0).ToInt64();
        return id == 0 ? null : id;
    }
    private static void ValidateTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Length > 128) RpcErrors.RpcErrors400.TopicTitleEmpty.ThrowRpcError();
    }
    private static TUpdates Updates(params IUpdate[] changes) => new() { Users = [], Chats = [], Updates = new(changes), Date = Now, Seq = 0 };
}
