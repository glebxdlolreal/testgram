using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Emoji;
using MyTelegram.Messenger.Services.Stickers;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Look for <a href="https://corefork.telegram.org/api/custom-emoji">custom emojis</a> associated to a UTF8 emoji
/// Possible errors
/// Code Type Description
/// 400 EMOTICON_EMPTY The emoji is empty.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.searchCustomEmoji"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
///
/// <para>The <c>hash</c> in the request is one the <b>client</b> computed over its own cached list, so
/// the server has to arrive at the same number from the same ids or <c>emojiListNotModified</c> can
/// never fire. tdlib sends <c>get_recent_stickers_hash(found_stickers.sticker_ids_)</c>
/// (<c>StickersManager::reload_found_stickers</c>), i.e. the documented
/// <a href="https://corefork.telegram.org/api/offsets#hash-generation">hash generation</a> over the
/// document ids in the order the server returned them - which is what
/// <see cref="EmojiListHashHelper"/> implements. The cache expires after 300 s, so getting this wrong
/// means every tdlib client re-downloads the full id list for every emoji it searched, forever.</para>
/// </remarks>
internal sealed class SearchCustomEmojiHandler(IMongoDatabase mongoDatabase) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSearchCustomEmoji, MyTelegram.Schema.IEmojiList>
{
    protected override async Task<MyTelegram.Schema.IEmojiList> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestSearchCustomEmoji obj)
    {
        var emoticon = ReactionKey.Normalize(obj.Emoticon?.Trim());
        if (string.IsNullOrEmpty(emoticon))
        {
            RpcErrors.RpcErrors400.EmoticonEmpty.ThrowRpcError();
        }

        var emoticons = await ResolveEmoticonsAsync(emoticon);
        var documentIds = await FindCustomEmojiDocumentIdsAsync(emoticons);
        var hash = EmojiListHashHelper.ComputeHash(documentIds);
        if (obj.Hash != 0 && obj.Hash == hash)
        {
            return new TEmojiListNotModified();
        }

        return new TEmojiList
        {
            Hash = hash,
            DocumentId = new TVector<long>(documentIds)
        };
    }

    private async Task<HashSet<string>> ResolveEmoticonsAsync(string emoticon)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { emoticon };
        var keywordCollection = mongoDatabase.GetCollection<BsonDocument>("emoji_keywords");
        // Expand only from an exact keyword match. Looking up every keyword row that
        // merely contains the emoji pulls in broad buckets such as "animated emoji",
        // which then makes 😀 resolve to unrelated documents like ❤.
        var filter = Builders<BsonDocument>.Filter.Eq("Keyword", emoticon);
        var keywordDocs = await keywordCollection.Find(filter).ToListAsync();
        foreach (var doc in keywordDocs)
        {
            if (!doc.Contains("Emoticons") || !doc["Emoticons"].IsBsonArray)
            {
                continue;
            }

            foreach (var value in doc["Emoticons"].AsBsonArray)
            {
                if (value.IsString && !string.IsNullOrWhiteSpace(value.AsString))
                {
                    result.Add(ReactionKey.Normalize(value.AsString));
                }
            }
        }

        return result;
    }

    private async Task<List<long>> FindCustomEmojiDocumentIdsAsync(HashSet<string> emoticons)
    {
        var setCollection = mongoDatabase.GetCollection<BsonDocument>(StickerSetStore.CollectionName);
        var sets = await setCollection.Find(Builders<BsonDocument>.Filter.Eq("Emojis", true))
            .Project(Builders<BsonDocument>.Projection.Include("ShortName").Include("Slug")
                .Include("Packs").Include("Keywords"))
            .ToListAsync();
        var ids = new SortedSet<long>();
        foreach (var set in sets)
        {
            var name = StickerSetPackReader.ReadShortName(set);
            if (name.Equals("AnimatedEmojies", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("EmojiAnimations", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("EmojiGenericAnimations", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var pack in StickerSetPackReader.ReadPacks(set))
            {
                if (emoticons.Contains(ReactionKey.Normalize(pack.Emoticon)))
                {
                    ids.UnionWith(pack.Documents);
                }
            }

            foreach (var entry in StickerSetPackReader.ReadKeywords(set))
            {
                if (entry.Keyword.Any(word => emoticons.Contains(ReactionKey.Normalize(word))))
                {
                    ids.Add(entry.DocumentId);
                }
            }
        }

        var valid = await CustomEmojiAttributeHelper.LoadAsync(mongoDatabase, ids);
        return ids.Where(valid.ContainsKey).ToList();
    }
}
