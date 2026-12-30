using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Gifts received by a user or channel. Other profiles only expose the gifts their owner chose to
/// display; owners (and channel admins) see everything, filtered by the request flags.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.getSavedStarGifts"/> </c></para>
/// </summary>
internal sealed class GetSavedStarGiftsHandler(
    IMongoDatabase mongoDatabase,
    IStarGiftAccessService access,
    IStarGiftCollectionService collections,
    IUserConverterService userConverterService,
    IChatConverterService chatConverterService, IGiftIssuer issuer) : RpcResultObjectHandler<RequestGetSavedStarGifts, ISavedStarGifts>
{
    protected override async Task<ISavedStarGifts> HandleCoreAsync(IRequestInput input, RequestGetSavedStarGifts obj)
    {
        var owner = await access.ResolveOwnerAsync(input, obj.Peer);
        var f = Builders<SavedStarGiftDocument>.Filter;
        var filter = owner.SavedFilter & f.Ne(d => d.Converted, true);

        if (!owner.CanManage || obj.ExcludeUnsaved) filter &= f.Eq(d => d.Saved, true);
        if (obj.ExcludeSaved) filter &= f.Eq(d => d.Saved, false);
        if (obj.ExcludeUnique) filter &= f.Eq(d => d.IsUnique, false);

        var types = await mongoDatabase.GetCollection<StarGiftDocument>("star-gifts").Find(FilterDefinition<StarGiftDocument>.Empty).ToListAsync();
        if (obj.ExcludeUnlimited)
        {
            var unlimited = types.Where(t => !t.Limited).Select(t => t.GiftId).ToList();
            filter &= f.Or(f.Eq(d => d.IsUnique, true), f.Nin(d => d.GiftId, unlimited));
        }

        var upgradableTypes = types.Where(t => t.UpgradeStars is > 0).Select(t => t.GiftId).ToList();
        if (obj.ExcludeUpgradable) filter &= f.Or(f.Eq(d => d.IsUnique, true), f.Nin(d => d.GiftId, upgradableTypes));
        if (obj.ExcludeUnupgradable) filter &= f.Or(f.Eq(d => d.IsUnique, true), f.In(d => d.GiftId, upgradableTypes));
        if (obj.PeerColorAvailable)
        {
            var colorTypes = types.Where(t => t.PeerColorAvailable).Select(t => t.GiftId).ToList();
            filter &= f.Eq(d => d.IsUnique, true) & f.In(d => d.GiftId, colorTypes);
        }

        StarGiftCollectionDocument? collection = null;
        if (obj.CollectionId.HasValue)
        {
            collection = await collections.FindAsync(owner, obj.CollectionId.Value);
            if (collection == null)
            {
                StarGiftErrors.CollectionIdInvalid();
            }

            var itemFilters = collection!.Items.Select(StarGiftCollectionService.ItemFilter).ToList();
            filter &= itemFilters.Count == 0 ? f.Where(_ => false) : f.Or(itemFilters);
        }

        var skip = int.TryParse(obj.Offset, out var parsed) && parsed > 0 ? parsed : 0;
        var limit = obj.Limit is > 0 and <= 200 ? obj.Limit : 100;
        var collection0 = mongoDatabase.GetCollection<SavedStarGiftDocument>("saved-star-gifts");
        var total = (int)await collection0.CountDocumentsAsync(filter);

        List<SavedStarGiftDocument> docs;
        if (collection != null)
        {
            // A collection is shown in its own order.
            var all = await collection0.Find(filter).ToListAsync();
            docs = collection.Items
                .Select(item => all.FirstOrDefault(d => StarGiftCollectionHelper.Matches(item, d, d.MessageId > 0 ? d.MessageId : d.LocalMsgId)))
                .Where(d => d != null).Select(d => d!).Distinct().Skip(skip).Take(limit).ToList();
        }
        else if (obj.SortByValue)
        {
            var sort = Builders<SavedStarGiftDocument>.Sort
                .Descending(d => d.Stars)
                .Descending(d => d.Date)
                .Descending(d => d.Id);
            docs = await collection0.Find(filter).Sort(sort).Skip(skip).Limit(limit).ToListAsync();
        }
        else
        {
            docs = await FindSortedByPinAndDateAsync(collection0, filter, skip, limit);
        }

        var builder = await SavedStarGiftTlBuilder.CreateAsync(mongoDatabase, docs);
        var gifts = new TVector<ISavedStarGift>();
        foreach (var doc in docs)
        {
            var saved = await builder.BuildAsync(doc, owner.CanManage);
            if (owner.CanManage && builder.GetUnique(doc) is { Burned: false, NftOwnerAddress: null,
                    NftJob: null, ResellStars: 0, ResellTon: 0 } unique && issuer.Supports(unique.GiftId))
                saved.CanExportAt = (int)Math.Min(int.MaxValue, Math.Max(unique.IncidentHoldUntil ?? 0,
                    Math.Max(doc.CanTransferAt ?? 0, Math.Max(unique.TransferLockedUntil ?? 0, Math.Max(unique.Date, 1)))));
            gifts.Add(saved);
        }

        if (owner.IsChannel) builder.ChannelIds.Add(owner.ChannelId);
        var users = builder.UserIds.Count > 0
            ? await userConverterService.GetUserListAsync(input, builder.UserIds.ToList())
            : [];
        var chats = builder.ChannelIds.Count > 0
            ? await chatConverterService.GetChannelListAsync(input, builder.ChannelIds.ToList())
            : [];

        bool? notifications = null;
        if (owner.IsChannel && owner.CanManage)
        {
            var pref = await mongoDatabase.GetCollection<BsonDocument>(StarGiftChannelNotifications.CollectionName)
                .Find(Builders<BsonDocument>.Filter.Eq("_id", $"{owner.ChannelId}-{input.UserId}")).FirstOrDefaultAsync();
            notifications = pref == null || pref["enabled"].ToBoolean();
        }

        return new TSavedStarGifts
        {
            Count = total,
            Gifts = gifts,
            NextOffset = skip + docs.Count < total ? (skip + docs.Count).ToString() : null,
            ChatNotificationsEnabled = notifications,
            Chats = new TVector<IChat>(chats.Cast<IChat>()),
            Users = new TVector<IUser>(users.Cast<IUser>()),
        };
    }

    internal static Task<List<SavedStarGiftDocument>> FindSortedByPinAndDateAsync(
        IMongoCollection<SavedStarGiftDocument> collection,
        FilterDefinition<SavedStarGiftDocument> filter,
        int skip,
        int limit)
    {
        // PinnedOrder is meaningful only when PinnedToTop is true. Sorting unpinned gifts by
        // PinnedOrder directly causes legacy documents (missing PinnedOrder) to sort ahead of
        // newer documents (PinnedOrder = 0) under MongoDB's BSON comparison order (missing < 0),
        // and would also sink unpinned gifts carrying a stale non-zero PinnedOrder.
        var isPinned = new BsonDocument("$eq", new BsonArray { "$PinnedToTop", true });
        var addSortFields = new BsonDocument("$addFields", new BsonDocument
        {
            { "__sortPinned", new BsonDocument("$cond", new BsonArray { isPinned, 0, 1 }) },
            { "__sortPinnedOrder", new BsonDocument("$cond", new BsonArray { isPinned, new BsonDocument("$ifNull", new BsonArray { "$PinnedOrder", 0 }), 0 }) },
        });

        return collection.Aggregate()
            .Match(filter)
            .AppendStage<BsonDocument>(addSortFields)
            .Sort(new BsonDocument
            {
                { "__sortPinned", 1 },
                { "__sortPinnedOrder", 1 },
                { "Date", -1 },
                { "_id", -1 },
            })
            .Skip(skip)
            .Limit(limit)
            .Project<SavedStarGiftDocument>(new BsonDocument
            {
                { "__sortPinned", 0 },
                { "__sortPinnedOrder", 0 },
            })
            .ToListAsync();
    }
}
