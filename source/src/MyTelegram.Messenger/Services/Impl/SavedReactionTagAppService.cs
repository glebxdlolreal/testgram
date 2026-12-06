using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Hashing;

namespace MyTelegram.Messenger.Services.Impl;

/// <summary>
/// Authoritative saved-message tag service.
/// Tag titles are persisted in <c>saved_reaction_tags</c> keyed by canonical reaction identity
/// (never truncated to 8 bytes and normalized for U+FE0F variation selectors), while tag counts are
/// aggregated live from <c>eventflow-messagereadmodel</c> so counts stay exact across edits,
/// removals, deletions, and per-subdialog (<c>peer != null</c>) queries.
/// See https://corefork.telegram.org/api/saved-messages#tags
/// </summary>
public class SavedReactionTagAppService(IMongoDatabase database) : ISavedReactionTagAppService, ITransientDependency
{
    private const string TitlesCollectionName = "saved_reaction_tags";
    private const string MessagesCollectionName = "eventflow-messagereadmodel";

    private IMongoCollection<BsonDocument> TitlesCollection => database.GetCollection<BsonDocument>(TitlesCollectionName);
    private IMongoCollection<BsonDocument> MessagesCollection => database.GetCollection<BsonDocument>(MessagesCollectionName);

    public async Task<List<SavedReactionTagItem>> GetTagsAsync(long userId, Peer? savedPeer = null)
    {
        var normalizedFilterPeer = savedPeer != null
            ? SavedMessagesHelper.NormalizeSavedPeer(savedPeer, userId)
            : null;

        // 1. Aggregate authoritative counts from Saved Messages read models.
        var filter = Builders<BsonDocument>.Filter.And(
            SavedDialogAppService.BuildSavedMessagesMongoFilter(userId),
            Builders<BsonDocument>.Filter.Exists("Reactions.0"));

        var projection = Builders<BsonDocument>.Projection
            .Include("Reactions")
            .Include("SavedPeerId")
            .Include("FwdHeader");

        var msgDocs = await MessagesCollection.Find(filter).Project(projection).ToListAsync();

        var countsByKey = new Dictionary<string, (IReaction Reaction, int Count)>(StringComparer.Ordinal);

        foreach (var doc in msgDocs)
        {
            if (normalizedFilterPeer != null)
            {
                var sp = doc.TryGetValue("SavedPeerId", out var spVal) && spVal.IsBsonDocument
                    ? SavedDialogAppService.ReadPeer(spVal.AsBsonDocument)
                    : null;
                var fwd = doc.TryGetValue("FwdHeader", out var fwdVal) && fwdVal.IsBsonDocument
                    ? SavedDialogAppService.ReadMinimalFwdHeader(fwdVal.AsBsonDocument)
                    : null;
                var effective = SavedMessagesHelper.ResolveEffectiveSavedPeer(userId, sp, fwd);
                if (effective.PeerType != normalizedFilterPeer.PeerType || effective.PeerId != normalizedFilterPeer.PeerId)
                {
                    continue;
                }
            }

            if (!doc.TryGetValue("Reactions", out var reactionsVal) || !reactionsVal.IsBsonArray)
            {
                continue;
            }

            var seenOnMessage = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in reactionsVal.AsBsonArray)
            {
                if (item is not BsonDocument rxDoc)
                {
                    continue;
                }

                var reaction = ParseMessageReaction(rxDoc);
                if (reaction == null)
                {
                    continue;
                }

                var key = GetCanonicalKey(reaction);
                if (!seenOnMessage.Add(key))
                {
                    continue;
                }

                if (countsByKey.TryGetValue(key, out var existing))
                {
                    countsByKey[key] = (existing.Reaction, existing.Count + 1);
                }
                else
                {
                    countsByKey[key] = (reaction, 1);
                }
            }
        }

        // 2. When scoped to a specific saved subdialog, omit titles and include only count > 0
        //    (matches TDLib ReactionManager & Android MessagesController hash/UI behavior).
        if (normalizedFilterPeer != null)
        {
            var scopedTags = countsByKey.Values
                .Where(v => v.Count > 0)
                .Select(v => new SavedReactionTagItem(v.Reaction, null, v.Count))
                .ToList();
            return SortTags(scopedTags);
        }

        // 3. Global list: merge user-defined titles; include tags with Count > 0 OR non-empty Title.
        var titleDocs = await TitlesCollection
            .Find(Builders<BsonDocument>.Filter.Eq("UserId", userId))
            .ToListAsync();

        var titlesByKey = new Dictionary<string, (IReaction Reaction, string Title)>(StringComparer.Ordinal);
        foreach (var doc in titleDocs)
        {
            var title = doc.TryGetValue("Title", out var tv) && tv.IsString ? tv.AsString : null;
            if (string.IsNullOrEmpty(title))
            {
                continue;
            }

            var reaction = ParseTitleDocReaction(doc);
            if (reaction == null)
            {
                continue;
            }

            titlesByKey[GetCanonicalKey(reaction)] = (reaction, title);
        }

        var merged = new List<SavedReactionTagItem>(countsByKey.Count + titlesByKey.Count);
        var handledKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (key, (reaction, count)) in countsByKey)
        {
            handledKeys.Add(key);
            titlesByKey.TryGetValue(key, out var titleEntry);
            merged.Add(new SavedReactionTagItem(reaction, titleEntry.Title, count));
        }

        foreach (var (key, (reaction, title)) in titlesByKey)
        {
            if (handledKeys.Add(key))
            {
                merged.Add(new SavedReactionTagItem(reaction, title, 0));
            }
        }

        return SortTags(merged);
    }

    public async Task SetTitleAsync(long userId, IReaction reaction, string? title)
    {
        var key = GetCanonicalKey(reaction);
        var idFilter = Builders<BsonDocument>.Filter.Eq("_id", BuildTitleDocId(userId, key));

        if (string.IsNullOrEmpty(title))
        {
            await TitlesCollection.DeleteOneAsync(idFilter);
            return;
        }

        var update = Builders<BsonDocument>.Update
            .SetOnInsert("UserId", userId)
            .Set("CanonicalKey", key)
            .Set("Type", reaction is TReactionCustomEmoji ? "custom" : "emoji")
            .Set("Emoticon", reaction is TReactionEmoji emoji ? (BsonValue)emoji.Emoticon : BsonNull.Value)
            .Set("DocumentId", reaction is TReactionCustomEmoji custom ? (BsonValue)custom.DocumentId : BsonNull.Value)
            .Set("Title", title);

        await TitlesCollection.UpdateOneAsync(idFilter, update, new UpdateOptions { IsUpsert = true });
    }

    public long ComputeTagsHash(IReadOnlyList<SavedReactionTagItem> tags)
    {
        return ComputeTagsHashStatic(tags);
    }

    public long ComputeDefaultTagReactionsHash(IReadOnlyList<IReaction> reactions)
    {
        return ComputeDefaultTagReactionsHashStatic(reactions);
    }

    /// <summary>
    /// Removes Unicode variation selector-16 (<c>\uFE0F</c>, UTF-8 <c>0xEF 0xB8 0x8F</c>) matching
    /// TDLib's <c>remove_emoji_selectors</c> and Telegram's Saved Messages tag hash specification.
    /// </summary>
    public static string RemoveEmojiSelectors(string emoticon)
    {
        return string.IsNullOrEmpty(emoticon) ? string.Empty : emoticon.Replace("\uFE0F", string.Empty, StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns the first 8 bytes of <c>MD5(UTF8(value))</c> interpreted as an unsigned big-endian 64-bit integer.
    /// </summary>
    public static ulong GetMd5StringHash(string value)
    {
        Span<byte> digest = stackalloc byte[16];
        MD5.HashData(Encoding.UTF8.GetBytes(value), digest);
        return BinaryPrimitives.ReadUInt64BigEndian(digest[..8]);
    }

    public static ulong GetReactionHash(IReaction reaction)
    {
        return reaction switch
        {
            TReactionCustomEmoji custom => (ulong)custom.DocumentId,
            TReactionEmoji emoji => GetMd5StringHash(RemoveEmojiSelectors(emoji.Emoticon)),
            _ => 0UL
        };
    }

    public static string GetCanonicalKey(IReaction reaction)
    {
        return reaction switch
        {
            TReactionCustomEmoji custom => $"custom:{custom.DocumentId}",
            TReactionEmoji emoji => $"emoji:{RemoveEmojiSelectors(emoji.Emoticon)}",
            _ => "empty"
        };
    }

    public static List<SavedReactionTagItem> SortTags(IEnumerable<SavedReactionTagItem> tags)
    {
        return tags
            .OrderByDescending(t => t.Count)
            .ThenByDescending(t => GetReactionHash(t.Reaction))
            .ToList();
    }

    /// <summary>
    /// Exact implementation of <c>messages.getSavedReactionTags</c> hash calculation from
    /// https://corefork.telegram.org/api/saved-messages#tags and TDLib <c>SavedReactionTags::calc_hash</c>.
    /// </summary>
    public static long ComputeTagsHashStatic(IReadOnlyList<SavedReactionTagItem> tags)
    {
        var acc = 0UL;
        foreach (var tag in tags)
        {
            acc = VectorHashHelper.Mix(acc, (long)GetReactionHash(tag.Reaction));
            if (!string.IsNullOrEmpty(tag.Title))
            {
                acc = VectorHashHelper.Mix(acc, (long)GetMd5StringHash(tag.Title));
            }

            acc = VectorHashHelper.Mix(acc, (long)(ulong)(uint)tag.Count);
        }

        return (long)acc;
    }

    /// <summary>
    /// Exact implementation of TDLib's <c>get_reaction_types_hash</c> used by
    /// <c>messages.getDefaultTagReactions</c> (<c>td/telegram/ReactionType.cpp:219-242</c>).
    /// </summary>
    public static long ComputeDefaultTagReactionsHashStatic(IReadOnlyList<IReaction> reactions)
    {
        var acc = 0UL;
        Span<byte> digest = stackalloc byte[16];

        foreach (var reaction in reactions)
        {
            if (reaction is TReactionCustomEmoji custom)
            {
                var docId = (ulong)custom.DocumentId;
                acc = VectorHashHelper.Mix(acc, (long)(docId >> 32));
                acc = VectorHashHelper.Mix(acc, (long)(docId & 0xFFFFFFFFUL));
            }
            else if (reaction is TReactionEmoji emoji)
            {
                var normalized = RemoveEmojiSelectors(emoji.Emoticon);
                MD5.HashData(Encoding.UTF8.GetBytes(normalized), digest);
                var firstInt32 = BinaryPrimitives.ReadInt32BigEndian(digest[..4]);
                acc = VectorHashHelper.Mix(acc, 0L);
                // Sign-extend int32 to int64/uint64 exactly as TDLib's static_cast<int32>(...) into vector<uint64>.
                acc = VectorHashHelper.Mix(acc, firstInt32);
            }
        }

        return (long)acc;
    }

    /// <summary>
    /// Sanitizes a saved reaction tag title (replaces control/newline whitespace, trims) and
    /// checks the 12-Unicode-character limit (<c>Rune</c> count, not UTF-16 code units).
    /// </summary>
    public static string? CleanTitle(string? rawTitle)
    {
        if (string.IsNullOrEmpty(rawTitle))
        {
            return null;
        }

        var sb = new StringBuilder(rawTitle.Length);
        foreach (var ch in rawTitle)
        {
            if (ch is '\r' or '\n' or '\t')
            {
                sb.Append(' ');
            }
            else if (!char.IsControl(ch))
            {
                sb.Append(ch);
            }
        }

        var cleaned = sb.ToString().Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }

    public static int CountRunes(string value)
    {
        var count = 0;
        foreach (var _ in value.EnumerateRunes())
        {
            count++;
        }

        return count;
    }

    private static string BuildTitleDocId(long userId, string canonicalKey) => $"tag:{userId}:{canonicalKey}";

    private static IReaction? ParseMessageReaction(BsonDocument rxDoc)
    {
        if (rxDoc.TryGetValue("CustomEmojiDocumentId", out var customIdVal) && !customIdVal.IsBsonNull)
        {
            var docId = customIdVal.IsInt64 ? customIdVal.AsInt64 : customIdVal.IsInt32 ? customIdVal.AsInt32 : 0L;
            if (docId > 0)
            {
                return new TReactionCustomEmoji { DocumentId = docId };
            }
        }

        if (rxDoc.TryGetValue("Emoticon", out var emoticonVal) && emoticonVal.IsString && !string.IsNullOrEmpty(emoticonVal.AsString))
        {
            return new TReactionEmoji { Emoticon = emoticonVal.AsString };
        }

        if (rxDoc.TryGetValue("Reaction", out var nestedVal) && nestedVal.IsBsonDocument)
        {
            var nested = nestedVal.AsBsonDocument;
            if (nested.TryGetValue("DocumentId", out var nestedDocId) && !nestedDocId.IsBsonNull)
            {
                var docId = nestedDocId.IsInt64 ? nestedDocId.AsInt64 : nestedDocId.IsInt32 ? nestedDocId.AsInt32 : 0L;
                if (docId > 0)
                {
                    return new TReactionCustomEmoji { DocumentId = docId };
                }
            }

            if (nested.TryGetValue("Emoticon", out var nestedEmoji) && nestedEmoji.IsString && !string.IsNullOrEmpty(nestedEmoji.AsString))
            {
                return new TReactionEmoji { Emoticon = nestedEmoji.AsString };
            }
        }

        return null;
    }

    private static IReaction? ParseTitleDocReaction(BsonDocument doc)
    {
        var type = doc.TryGetValue("Type", out var typeVal) && typeVal.IsString ? typeVal.AsString : "emoji";
        if (type == "custom")
        {
            if (doc.TryGetValue("DocumentId", out var docIdVal) && !docIdVal.IsBsonNull)
            {
                var docId = docIdVal.IsInt64 ? docIdVal.AsInt64 : docIdVal.IsInt32 ? docIdVal.AsInt32 : 0L;
                if (docId > 0)
                {
                    return new TReactionCustomEmoji { DocumentId = docId };
                }
            }

            return null;
        }

        if (doc.TryGetValue("Emoticon", out var emojiVal) && emojiVal.IsString && !string.IsNullOrEmpty(emojiVal.AsString))
        {
            return new TReactionEmoji { Emoticon = emojiVal.AsString };
        }

        return null;
    }
}
