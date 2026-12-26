using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MyTelegram.Domain.Shared;
using MyTelegram.Schema;
using System.Text.RegularExpressions;

namespace MyTelegram.QueryHandlers.MongoDB.Messaging;

public static class MessageSearchPipeline
{
    private const string Collection = "eventflow-messagereadmodel";

    public static IAggregateFluent<BsonDocument> Match(IMongoDatabase database,
        FilterDefinition<BsonDocument> filter, MessageSearchMode mode, long userId)
    {
        var f = Builders<BsonDocument>.Filter;
        if (mode == MessageSearchMode.Mentions)
        {
            filter &= f.Eq("MentionedUserIds", userId);
        }

        var messages = database.GetCollection<BsonDocument>(Collection).Aggregate().Match(filter);
        if (mode != MessageSearchMode.Replies) return messages;

        // Message IDs are mailbox-local. An external reply can reuse a local ID.
        var lookup = new BsonDocument
        {
            { "from", Collection },
            { "let", new BsonDocument { { "owner", "$OwnerPeerId" }, { "peer", "$ToPeerId" },
                { "kind", "$ToPeerType" }, { "parent", "$ReplyToMsgId" } } },
            { "pipeline", new BsonArray
                {
                    new BsonDocument("$match", new BsonDocument
                    {
                        { "SenderUserId", userId }, { "IsQuickReplyMessage", new BsonDocument("$ne", true) },
                        { "$expr", new BsonDocument("$and", new BsonArray
                            {
                                Equal("OwnerPeerId", "owner"), Equal("MessageId", "parent"),
                                Equal("ToPeerId", "peer"), Equal("ToPeerType", "kind")
                            }) }
                    }),
                    new BsonDocument("$project", new BsonDocument("_id", 1)),
                    new BsonDocument("$limit", 1)
                } },
            { "as", "parentMatch" }
        };
        return messages.Match(f.Gt("ReplyToMsgId", 0) & f.Eq("ReplyTo.ReplyToPeerId", BsonNull.Value))
            .AppendStage<BsonDocument>(new BsonDocument("$lookup", lookup))
            .Match(f.Exists("parentMatch.0"))
            .Project<BsonDocument>(Builders<BsonDocument>.Projection.Exclude("parentMatch"));

        static BsonDocument Equal(string field, string variable) =>
            new("$eq", new BsonArray { "$" + field, "$$" + variable });
    }

    internal static BsonDocument Sort(bool global, bool ascending)
    {
        var sort = new BsonDocument();
        if (global) sort.Add("Date", -1);
        sort.Add("MessageId", ascending ? 1 : -1);
        if (global) sort.Add("OwnerPeerId", -1);
        return sort;
    }

    private static FilterDefinition<BsonDocument> MessageFilter(GetMessagesQuery query,
        Expression<Func<MessageReadModel, bool>> predicate)
    {
        var registry = BsonSerializer.SerializerRegistry;
        FilterDefinition<BsonDocument> filter = Builders<MessageReadModel>.Filter.Where(predicate)
            .Render(new RenderArgs<MessageReadModel>(registry.GetSerializer<MessageReadModel>(), registry));
        var f = Builders<BsonDocument>.Filter;
        if (query.MyMentionsOnly)
        {
            var mentions = f.Eq("MentionedUserIds", query.SelfUserId) | f.Eq("Entities2.UserId", query.SelfUserId);
            if (query.MentionNames is { Count: > 0 })
            {
                var names = string.Join("|", query.MentionNames.Select(Regex.Escape));
                mentions |= f.Eq("Entities2._t", nameof(TMessageEntityMention)) &
                    f.Regex("Message", new BsonRegularExpression($"@(?:{names})(?![a-z0-9_])", "i"));
            }
            filter &= mentions;
        }
        if (query.RoundVideoOnly || query.RoundVoiceOnly)
        {
            var round = f.Eq("Media2.Round", true) | f.Eq("Media2.Document.Attributes.RoundMessage", true);
            filter &= query.RoundVoiceOnly ? round | f.Eq("MessageType", (int)MessageType.Voice) : round;
        }
        if (query.PhoneCallMissedOnly)
            filter &= f.Eq("MessageAction.Reason._t", nameof(TPhoneCallDiscardReasonMissed));

        return filter;
    }

    internal static IAggregateFluent<BsonDocument> JoinTokens(IMongoDatabase database, GetMessagesQuery query,
        Expression<Func<MessageTokenReadModel, bool>> predicate)
    {
        var registry = BsonSerializer.SerializerRegistry;
        var filter = Builders<MessageTokenReadModel>.Filter.Where(predicate)
            .Render(new RenderArgs<MessageTokenReadModel>(registry.GetSerializer<MessageTokenReadModel>(), registry));
        var lookup = new BsonDocument
        {
            { "from", Collection },
            { "let", new BsonDocument { { "owner", "$OwnerPeerId" }, { "id", "$MessageId" } } },
            { "pipeline", new BsonArray
                {
                    new BsonDocument("$match", new BsonDocument("$expr", new BsonDocument("$and", new BsonArray
                    {
                        new BsonDocument("$eq", new BsonArray { "$OwnerPeerId", "$$owner" }),
                        new BsonDocument("$eq", new BsonArray { "$MessageId", "$$id" })
                    })))
                } },
            { "as", "row" }
        };
        var messages = GetMessagesQueryHandler.BuildBasePredicate(query with { Q = null });
        return database.GetCollection<BsonDocument>("eventflow-messagetokenreadmodel").Aggregate().Match(filter)
            .AppendStage<BsonDocument>(new BsonDocument("$lookup", lookup))
            .Unwind("row")
            .AppendStage<BsonDocument>(new BsonDocument("$replaceWith", "$row"))
            .Match(MessageFilter(query, messages));
    }

    internal static async Task<int> ReadAsync(IMongoDatabase database, IMessageEncryptionHelper encryption,
        GetMessagesQuery query, Expression<Func<MessageReadModel, bool>> predicate, CancellationToken ct,
        List<MessageReadModel>? page = null, int skip = 0, int limit = 0, bool ascending = false)
    {
        var pipeline = Match(database, MessageFilter(query, predicate), query.SearchMode, query.SelfUserId);
        var pattern = new MessageSearch(query.SearchMode, query.Q ?? "").TextPattern();
        if (page != null)
            pipeline = pipeline.Sort(Sort(query.IsSearchGlobal, ascending));

        if (pattern == null)
        {
            if (page == null) return (int)((await pipeline.Count().FirstOrDefaultAsync(ct))?.Count ?? 0);
            page.AddRange(await pipeline.Skip(skip).Limit(limit).As<MessageReadModel>().ToListAsync(ct));
            return page.Count;
        }

        // Encrypted rows have no searchable plaintext. Stream only the fields needed to verify
        // matches, then hydrate the requested page in one batch.
        var ids = new List<BsonValue>();
        var count = 0;
        using var cursor = await pipeline.Project<BsonDocument>(Builders<BsonDocument>.Projection
            .Include("OwnerPeerId").Include("MessageId").Include("EncryptedData").Include("Message"))
            .ToCursorAsync(ct);
        while (await cursor.MoveNextAsync(ct))
        {
            foreach (var doc in cursor.Current)
            {
                var text = doc.GetValue("Message", BsonNull.Value) as BsonString;
                var body = text?.Value ?? string.Empty;
                if (body.Length == 0 && doc.GetValue("EncryptedData", BsonNull.Value) is BsonBinaryData data && data.Bytes.Length > 0)
                    body = encryption.Decrypt(doc["OwnerPeerId"].ToInt64(), doc["MessageId"].ToInt32(), data.Bytes);
                if (!pattern.IsMatch(body)) continue;
                count++;
                if (page == null || count <= skip) continue;
                ids.Add(doc["_id"]);
                if (ids.Count == limit) break;
            }
            if (page != null && ids.Count == limit) break;
        }
        if (page != null && ids.Count > 0)
        {
            var rows = await database.GetCollection<MessageReadModel>(Collection)
                .Find(Builders<MessageReadModel>.Filter.In("_id", ids)).ToListAsync(ct);
            var byId = rows.ToDictionary(m => m.Id);
            foreach (var id in ids)
                if (byId.TryGetValue(id.AsString, out var row)) page.Add(row);
        }
        return count;
    }
}
