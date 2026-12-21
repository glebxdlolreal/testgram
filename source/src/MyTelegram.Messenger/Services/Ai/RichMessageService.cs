using System.Collections;
using MyTelegram.Messenger.Services.Documents;

namespace MyTelegram.Messenger.Services.Ai;

internal interface IRichMessageService
{
    Task<StoredRichMessage> StoreAsync(IRequestInput input, IInputRichMessage value);
    Task<StoredRichMessage> StoreAsync(IRequestInput input, TRichMessage resolved);
    Task<TRichMessage> ResolveAsync(IRequestInput input, IInputRichMessage value);
}

internal sealed class RichMessageService(IDocumentReader documents, IQueryProcessor queries, IAccessHashHelper2 hashes,
    ILayeredService<IPhotoConverter> photoConverters, IAppConfigHelper config, IFromMessagePeerResolver fromMessage, MyTelegram.Domain.Shared.IMessageEncryptionHelper encryption)
    : IRichMessageService, ITransientDependency
{
    public async Task<StoredRichMessage> StoreAsync(IRequestInput input, IInputRichMessage value)
    {
        await EnsurePostingAsync(input);
        return Encode(input, await ResolveAsync(input, value));
    }

    // Inline previews were resolved with the bot's file access hashes, not the selecting user's.
    public async Task<StoredRichMessage> StoreAsync(IRequestInput input, TRichMessage resolved)
    {
        await EnsurePostingAsync(input);
        return Encode(input, resolved);
    }

    private async Task EnsurePostingAsync(IRequestInput input)
    {
        // Only publication requires this permission. Drafts, translation and AI use ResolveAsync directly.
        switch (config.GetStringValue("rich_message_posting", "disabled"))
        {
            case "enabled":
                break;
            case "premium":
                var caller = await queries.ProcessAsync(new GetUserByIdQuery(input.UserId));
                if (caller?.Premium != true)
                    RpcErrors.RpcErrors403.PremiumAccountRequired.ThrowRpcError();
                break;
            default:
                RpcErrors.RpcErrors403.ChatWriteForbidden.ThrowRpcError();
                break;
        }
    }

    private StoredRichMessage Encode(IRequestInput input, TRichMessage resolved)
    {
        var bytes = resolved.ToBytes()!;
        return encryption.IsEnabled
            ? new StoredRichMessage(encryption.Encrypt(input.UserId, Convert.ToBase64String(bytes)), input.UserId)
            : new StoredRichMessage(bytes);
    }

    public async Task<TRichMessage> ResolveAsync(IRequestInput input, IInputRichMessage value)
    {
        var docRefs = new List<TInputDocument>();
        var photoRefs = new List<TInputPhoto>();
        var userIds = new HashSet<long>();
        var files = new Dictionary<string, long>(StringComparer.Ordinal);
        TVector<IPageBlock> blocks;
        switch (value)
        {
            case TInputRichMessage rich:
                foreach (var d in rich.Documents ?? []) docRefs.Add(d as TInputDocument ?? throw RichMarkup.Invalid());
                foreach (var p in rich.Photos ?? []) photoRefs.Add(p as TInputPhoto ?? throw RichMarkup.Invalid());
                foreach (var u in rich.Users ?? [])
                {
                    if (u is TInputUserFromMessage m)
                        userIds.Add(await fromMessage.ResolveUserIdAsync(input, m.Peer, m.MsgId, m.UserId));
                    else if (u is TInputUser v)
                    {
                        await hashes.CheckAccessHashAsync(input, u);
                        userIds.Add(v.UserId);
                    }
                    else if (u is TInputUserSelf) userIds.Add(input.UserId);
                    else throw RichMarkup.Invalid();
                }
                blocks = rich.Blocks;
                break;
            case TInputRichMessageHTML html:
                blocks = Parse(html.Html, false, html.Files);
                break;
            case TInputRichMessageMarkdown md:
                blocks = Parse(md.Markdown, true, md.Files);
                break;
            default: throw RichMarkup.Invalid();
        }

        if (blocks == null || blocks.Count == 0) throw RichMarkup.Invalid();
        var docIds = docRefs.Select(x => x.Id).ToHashSet();
        var photoIds = photoRefs.Select(x => x.Id).ToHashSet();
        var emojiIds = new HashSet<long>();
        var count = 0;
        var length = 0;
        var maxDepth = config.GetInt32Value("rich_message_max_depth", 16);
        var maxBlocks = config.GetInt32Value("rich_message_max_blocks", 500);
        var maxLength = config.GetInt32Value("rich_message_length_limit", 32768);
        var maxTableColumns = config.GetInt32Value("rich_message_max_table_cols", 20);
        var maxMedia = config.GetInt32Value("rich_message_max_media", 50);
        InspectBlocks(blocks, 1);
        if (photoRefs.Count + docRefs.Count + emojiIds.Count > maxMedia) throw RichMarkup.Invalid();

        var storedDocs = await documents.GetAsync(docIds.Union(emojiIds).ToArray());
        var mappedDocs = new Dictionary<long, TDocument>();
        foreach (var id in docIds.Union(emojiIds))
        {
            if (!storedDocs.TryGetValue(id, out var d)) throw RichMarkup.Invalid();
            var doc = documents.Map(d);
            if (emojiIds.Contains(id) && !doc.Attributes.OfType<TDocumentAttributeCustomEmoji>().Any()) throw RichMarkup.Invalid();
            mappedDocs.Add(id, doc);
        }
        foreach (var d in docRefs) await CheckHash(d.Id, d.AccessHash, storedDocs[d.Id].AccessHash, AccessHashType.Document);
        var result = new TRichMessage { Blocks = blocks, Rtl = value.Rtl, Documents = [.. mappedDocs.Values], Photos = [] };
        if (photoRefs.Count > 0)
        {
            var photos = (await queries.ProcessAsync(new GetPhotosByPhotoIdLisQuery([.. photoIds]))).ToDictionary(p => p.PhotoId);
            foreach (var p in photoRefs)
            {
                if (!photos.TryGetValue(p.Id, out var photo)) throw RichMarkup.Invalid();
                await CheckHash(p.Id, p.AccessHash, photo.AccessHash, AccessHashType.Photo);
            }
            foreach (var p in photos.Values) result.Photos.Add(photoConverters.GetConverter(Layers.LayerLatest).ToPhoto(p));
        }
        return result;

        async ValueTask CheckHash(long id, long hash, long stored, AccessHashType type)
        {
            if (hash == 0 || (hash != stored && !await hashes.IsAccessHashValidAsync(input, id, hash, type)))
                hashes.CreateRpcError(type).ThrowRpcError();
        }

        TVector<IPageBlock> Parse(string content, bool markdown, TVector<IInputRichFile>? attachments)
        {
            if (string.IsNullOrWhiteSpace(content) || content.Length > config.GetInt32Value("rich_message_length_limit", 32768))
                throw RichMarkup.Invalid();
            foreach (var attachment in attachments ?? [])
            {
                switch (attachment)
                {
                    case TInputRichFileDocument { Document: TInputDocument d } f when files.TryAdd(f.Id, d.Id):
                        docRefs.Add(d); break;
                    case TInputRichFilePhoto { Photo: TInputPhoto p } f when files.TryAdd(f.Id, p.Id):
                        photoRefs.Add(p); break;
                    default: throw RichMarkup.Invalid();
                }
            }
            return RichMarkup.Parse(content, markdown, files);
        }

        void InspectBlocks(TVector<IPageBlock> items, int depth)
        {
            for (var i = 0; i < items.Count; i++)
            {
                items[i] = ResolveBlock(items[i]);
                Inspect(items[i], depth);
            }
        }

        static IPageBlock ResolveBlock(IPageBlock block)
        {
            if (block is not TInputPageBlockMap map) return block;
            if (map.Geo is not TInputGeoPoint point ||
                !double.IsFinite(point.Lat) || !double.IsFinite(point.Long) ||
                Math.Abs(point.Lat) > 90 || Math.Abs(point.Long) > 180 ||
                map.W <= 0 || map.H <= 0 || map.Zoom < 0)
                throw RichMarkup.Invalid();
            return new TPageBlockMap
            {
                Geo = new TGeoPoint { Lat = point.Lat, Long = point.Long, AccuracyRadius = point.AccuracyRadius },
                Zoom = map.Zoom, W = map.W, H = map.H, Caption = map.Caption
            };
        }

        void Inspect(object node, int depth, bool link = true)
        {
            if (depth > maxDepth || count > maxBlocks || length > maxLength) throw RichMarkup.Invalid();
            if (node is IPageBlock && ++count > maxBlocks) throw RichMarkup.Invalid();
            switch (node)
            {
                case TPageBlockCover cover: cover.Cover = ResolveBlock(cover.Cover); break;
                case TPageTableRow row when row.Cells.Sum(cell => (long)Math.Max(1, cell.Colspan ?? 1)) > maxTableColumns:
                case TPageBlockPhoto p when !photoIds.Contains(p.PhotoId):
                case TPageBlockDocument d when !docIds.Contains(d.DocumentId):
                case TPageBlockVideo v when !docIds.Contains(v.VideoId):
                case TPageBlockAudio a when !docIds.Contains(a.AudioId):
                case TTextImage i when !docIds.Contains(i.DocumentId):
                case TTextMentionName m when !userIds.Contains(m.UserId):
                    throw RichMarkup.Invalid();
                case TTextCustomEmoji e: emojiIds.Add(e.DocumentId); break;
                case TTextUrl u when !MessageEntityValidator.IsAllowedUrl(u.Url): throw RichMarkup.Invalid();
                // These Instant View blocks can contain embedded webpages, channels and remote media.
                case TPageBlockEmbed or TPageBlockEmbedPost or TPageBlockChannel or TPageBlockRelatedArticles or TPageBlockUnsupported:
                    throw RichMarkup.Invalid();
            }
            // Explicit links, entities and code are opaque even when nested in other formatting.
            link = link && !value.Noautolink && node is not (TPageBlockPreformatted or TTextFixed
                or TTextUrl or TTextPhone or TTextEmail or TTextDate or TTextMentionName or TTextMention
                or TTextAutoUrl or TTextAutoEmail or TTextAutoPhone or TTextHashtag or TTextCashtag
                or TTextBankCard or TTextBotCommand or TTextTonAddress);
            foreach (var property in node.GetType().GetProperties())
            {
                switch (property.GetValue(node))
                {
                    case string s:
                        length += s.Length;
                        if (length > maxLength) throw RichMarkup.Invalid();
                        break;
                    case TVector<IPageBlock> children:
                        InspectBlocks(children, depth + 1);
                        break;
                    case TVector<IRichText> texts:
                        for (var i = 0; i < texts.Count; i++)
                        {
                            Inspect(texts[i], depth + 1, link);
                            if (link && texts[i] is TTextPlain plain)
                                texts[i] = RichMarkup.AutoLink(plain);
                        }
                        break;
                    case TTextPlain plain when link && property.PropertyType == typeof(IRichText):
                        Inspect(plain, depth + 1);
                        property.SetValue(node, RichMarkup.AutoLink(plain));
                        break;
                    case IEnumerable list:
                        foreach (var child in list.OfType<IObject>()) Inspect(child, depth + 1, link);
                        break;
                    case IObject child: Inspect(child, depth + 1, link); break;
                }
            }
        }
    }
}
