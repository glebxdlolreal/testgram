using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.StarGifts;

public interface IStarGiftCollectionService
{
    Task<IStarGiftCollection> CreateAsync(IRequestInput input, IInputPeer peer, string title, IList<IInputSavedStarGift>? gifts);
    Task<IStarGiftCollection> UpdateAsync(IRequestInput input, IInputPeer peer, int collectionId, string? title,
        IList<IInputSavedStarGift>? delete, IList<IInputSavedStarGift>? add, IList<IInputSavedStarGift>? order);
    Task ReorderAsync(IRequestInput input, IInputPeer peer, IList<int> order);
    Task DeleteAsync(IRequestInput input, IInputPeer peer, int collectionId);
    Task<List<IStarGiftCollection>> ListAsync(StarGiftOwner owner);
    Task<StarGiftCollectionDocument?> FindAsync(StarGiftOwner owner, int collectionId);
    Task<(StarGiftCollectionDocument Collection, List<IDocument> Icons)?> GetPreviewAsync(
        StarGiftOwner owner, int collectionId, int maxIcons = 4, CancellationToken cancellationToken = default);
}

/// <summary>
/// Gift collections of a user or channel profile.
/// See https://corefork.telegram.org/api/gifts#gift-collections
/// </summary>
public sealed class StarGiftCollectionService(IMongoDatabase mongoDatabase, IStarGiftAccessService access, IAppConfigHelper? appConfigHelper = null)
    : IStarGiftCollectionService, ITransientDependency
{
    private IMongoCollection<StarGiftCollectionDocument> Collections =>
        mongoDatabase.GetCollection<StarGiftCollectionDocument>("star-gift-collections");

    private async Task<StarGiftOwner> ManageableOwnerAsync(IRequestInput input, IInputPeer peer)
    {
        var owner = await access.ResolveOwnerAsync(input, peer);
        if (!owner.CanManage)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        return owner;
    }

    /// <summary>Resolves references to gifts the profile actually holds, in canonical form.</summary>
    private async Task<List<(StarGiftCollectionItem Item, SavedStarGiftDocument Gift)>> ResolveItemsAsync(
        IRequestInput input, StarGiftOwner owner, IEnumerable<IInputSavedStarGift> gifts)
    {
        var result = new List<(StarGiftCollectionItem, SavedStarGiftDocument)>();
        foreach (var inputGift in gifts)
        {
            var (gift, giftOwner) = await access.ResolveSavedAsync(input, inputGift);
            if (giftOwner.UserId != owner.UserId || giftOwner.ChannelId != owner.ChannelId)
            {
                StarGiftErrors.OwnerInvalid();
            }

            var msgId = owner.IsChannel ? (int?)null : await SavedStarGiftMsgIdHelper.ResolveAsync(mongoDatabase, gift);
            var item = StarGiftCollectionHelper.ToItem(gift, msgId);
            if (result.All(r => !StarGiftCollectionHelper.ItemEquals(r.Item1, item)))
            {
                result.Add((item, gift));
            }
        }

        return result;
    }

    public async Task<IStarGiftCollection> CreateAsync(IRequestInput input, IInputPeer peer, string title, IList<IInputSavedStarGift>? gifts)
    {
        var owner = await ManageableOwnerAsync(input, peer);
        title = ValidateTitle(title);

        var existing = await Collections.Find(owner.CollectionFilter).ToListAsync();
        if (existing.Count >= StarGiftLimits.GetCollectionsLimit(appConfigHelper))
        {
            StarGiftErrors.Throw("COLLECTIONS_TOO_MANY");
        }

        var items = await ResolveItemsAsync(input, owner, gifts ?? []);
        if (items.Count > StarGiftLimits.GetCollectionGiftsLimit(appConfigHelper))
        {
            StarGiftErrors.Throw("COLLECTION_GIFTS_TOO_MANY");
        }

        var doc = new StarGiftCollectionDocument
        {
            CollectionId = existing.Count == 0 ? 1 : existing.Max(c => c.CollectionId) + 1,
            OwnerUserId = owner.UserId,
            OwnerChannelId = owner.ChannelId,
            Title = title,
            SortOrder = existing.Count == 0 ? 0 : existing.Max(c => c.SortOrder) + 1,
            Date = DateTime.UtcNow.ToTimestamp(),
            Items = items.Select(i => i.Item).ToList()
        };
        await Collections.InsertOneAsync(doc);
        return await ToTlAsync(doc);
    }

    public async Task<IStarGiftCollection> UpdateAsync(IRequestInput input, IInputPeer peer, int collectionId, string? title,
        IList<IInputSavedStarGift>? delete, IList<IInputSavedStarGift>? add, IList<IInputSavedStarGift>? order)
    {
        var owner = await ManageableOwnerAsync(input, peer);
        var doc = await FindAsync(owner, collectionId);
        if (doc == null)
        {
            StarGiftErrors.CollectionIdInvalid();
        }

        if (title != null)
        {
            doc!.Title = ValidateTitle(title);
        }

        if (delete?.Count > 0)
        {
            var toRemove = (await ResolveItemsAsync(input, owner, delete)).Select(i => i.Item).ToList();
            doc!.Items.RemoveAll(item => toRemove.Any(r => StarGiftCollectionHelper.ItemEquals(item, r)));
        }

        if (add?.Count > 0)
        {
            foreach (var (item, _) in await ResolveItemsAsync(input, owner, add))
            {
                if (!doc!.Items.Any(x => StarGiftCollectionHelper.ItemEquals(x, item)))
                {
                    doc.Items.Add(item);
                }
            }
        }

        if (order?.Count > 0)
        {
            var ordered = (await ResolveItemsAsync(input, owner, order)).Select(i => i.Item).ToList();
            var kept = ordered.Where(o => doc!.Items.Any(x => StarGiftCollectionHelper.ItemEquals(x, o))).ToList();
            var rest = doc!.Items.Where(x => !kept.Any(o => StarGiftCollectionHelper.ItemEquals(x, o)));
            doc.Items = kept.Concat(rest).ToList();
        }

        if (doc!.Items.Count > StarGiftLimits.GetCollectionGiftsLimit(appConfigHelper))
        {
            StarGiftErrors.Throw("COLLECTION_GIFTS_TOO_MANY");
        }

        await Collections.ReplaceOneAsync(Builders<StarGiftCollectionDocument>.Filter.Eq(d => d.Id, doc.Id), doc);
        return await ToTlAsync(doc);
    }

    public async Task ReorderAsync(IRequestInput input, IInputPeer peer, IList<int> order)
    {
        var owner = await ManageableOwnerAsync(input, peer);
        var docs = await Collections.Find(owner.CollectionFilter).ToListAsync();
        if (order.Any(id => docs.All(d => d.CollectionId != id)))
        {
            StarGiftErrors.CollectionIdInvalid();
        }

        var position = 0;
        foreach (var id in order.Concat(docs.OrderBy(d => d.SortOrder).Select(d => d.CollectionId)).Distinct())
        {
            await Collections.UpdateOneAsync(owner.CollectionFilter & Builders<StarGiftCollectionDocument>.Filter.Eq(d => d.CollectionId, id),
                Builders<StarGiftCollectionDocument>.Update.Set(d => d.SortOrder, position++));
        }
    }

    public async Task DeleteAsync(IRequestInput input, IInputPeer peer, int collectionId)
    {
        var owner = await ManageableOwnerAsync(input, peer);
        var result = await Collections.DeleteOneAsync(owner.CollectionFilter &
                                                      Builders<StarGiftCollectionDocument>.Filter.Eq(d => d.CollectionId, collectionId));
        if (result.DeletedCount == 0)
        {
            StarGiftErrors.CollectionIdInvalid();
        }
    }

    public async Task<List<IStarGiftCollection>> ListAsync(StarGiftOwner owner)
    {
        var docs = (await Collections.Find(owner.CollectionFilter).ToListAsync())
            .OrderBy(d => d.SortOrder)
            .ThenBy(d => d.CollectionId)
            .ToList();
        var result = new List<IStarGiftCollection>();
        foreach (var doc in docs)
        {
            result.Add(await ToTlAsync(doc));
        }

        return result;
    }

    public Task<StarGiftCollectionDocument?> FindAsync(StarGiftOwner owner, int collectionId) =>
        Collections.Find(owner.CollectionFilter & Builders<StarGiftCollectionDocument>.Filter.Eq(d => d.CollectionId, collectionId))
            .FirstOrDefaultAsync()!;

    public async Task<(StarGiftCollectionDocument Collection, List<IDocument> Icons)?> GetPreviewAsync(
        StarGiftOwner owner, int collectionId, int maxIcons = 4, CancellationToken cancellationToken = default)
    {
        var doc = await Collections
            .Find(owner.CollectionFilter & Builders<StarGiftCollectionDocument>.Filter.Eq(d => d.CollectionId, collectionId))
            .FirstOrDefaultAsync(cancellationToken);
        if (doc == null)
        {
            return null;
        }

        var icons = new List<IDocument>();
        var items = doc.Items.Take(Math.Clamp(maxIcons, 1, 8)).ToList();
        if (items.Count > 0)
        {
            var itemFilters = items.Select(ItemFilter).ToList();
            var candidates = await mongoDatabase.GetCollection<SavedStarGiftDocument>("saved-star-gifts")
                .Find(owner.SavedFilter & Builders<SavedStarGiftDocument>.Filter.Or(itemFilters))
                .ToListAsync(cancellationToken);

            var matched = new List<SavedStarGiftDocument>();
            foreach (var item in items)
            {
                var gift = candidates.FirstOrDefault(g =>
                    StarGiftCollectionHelper.Matches(item, g, g.MessageId > 0 ? g.MessageId : g.LocalMsgId));
                if (gift != null)
                {
                    matched.Add(gift);
                }
            }

            if (matched.Count > 0)
            {
                var builder = await SavedStarGiftTlBuilder.CreateAsync(mongoDatabase, matched);
                foreach (var gift in matched)
                {
                    var icon = builder.BuildGift(gift) switch
                    {
                        TStarGift s => s.Sticker,
                        TStarGiftUnique u => u.Attributes.OfType<TStarGiftAttributeModel>().FirstOrDefault()?.Document,
                        _ => null
                    };
                    if (icon != null)
                    {
                        icons.Add(icon);
                    }
                }
            }
        }

        return (doc, icons);
    }

    /// <summary>The collection icon is the sticker of its first gift.</summary>
    private async Task<IStarGiftCollection> ToTlAsync(StarGiftCollectionDocument doc)
    {
        IDocument? icon = null;
        var first = doc.Items.FirstOrDefault();
        if (first != null)
        {
            var owner = new StarGiftOwner(doc.OwnerUserId, doc.OwnerChannelId, true);
            var candidates = await mongoDatabase.GetCollection<SavedStarGiftDocument>("saved-star-gifts")
                .Find(owner.SavedFilter & ItemFilter(first)).Limit(5).ToListAsync();
            var gift = candidates.FirstOrDefault(g => StarGiftCollectionHelper.Matches(first, g, g.MessageId > 0 ? g.MessageId : g.LocalMsgId));
            if (gift != null)
            {
                var builder = await SavedStarGiftTlBuilder.CreateAsync(mongoDatabase, [gift]);
                icon = builder.BuildGift(gift) switch
                {
                    TStarGift s => s.Sticker,
                    TStarGiftUnique u => u.Attributes.OfType<TStarGiftAttributeModel>().FirstOrDefault()?.Document,
                    _ => null
                };
            }
        }

        return StarGiftCollectionHelper.ToTl(doc, icon);
    }

    public static FilterDefinition<SavedStarGiftDocument> ItemFilter(StarGiftCollectionItem item)
    {
        var f = Builders<SavedStarGiftDocument>.Filter;
        if (!string.IsNullOrEmpty(item.Slug)) return f.Eq(d => d.UniqueSlug, item.Slug);
        if (item.SavedId.HasValue) return f.Eq(d => d.RandomId, item.SavedId.Value);
        if (item.MsgId.HasValue) return SavedStarGiftMsgIdHelper.MatchMsgId(item.MsgId.Value);
        return f.Where(_ => false);
    }

    private static string ValidateTitle(string title)
    {
        title = title.Trim();
        if (title.Length == 0 || title.Length > 32)
        {
            StarGiftErrors.Throw("COLLECTION_TITLE_INVALID");
        }

        return title;
    }
}
