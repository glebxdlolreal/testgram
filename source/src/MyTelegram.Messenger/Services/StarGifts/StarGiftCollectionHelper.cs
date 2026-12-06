using MyTelegram.Messenger.Services.Hashing;

namespace MyTelegram.Messenger.Services.StarGifts;

/// <summary>
/// Gift collections: references to owned gifts, their TL shape and hash.
/// See https://corefork.telegram.org/api/gifts#gift-collections
/// </summary>
public static class StarGiftCollectionHelper
{
    /// <summary>Canonical reference to a stored gift: collectibles by slug, channel gifts by saved_id, user gifts by msg_id.</summary>
    public static StarGiftCollectionItem ToItem(SavedStarGiftDocument doc, int? msgId) => doc.IsUnique && doc.UniqueSlug != null
        ? new StarGiftCollectionItem { Slug = doc.UniqueSlug }
        : doc.OwnerChannelId > 0
            ? new StarGiftCollectionItem { SavedId = doc.RandomId }
            : new StarGiftCollectionItem { MsgId = msgId };

    public static bool Matches(StarGiftCollectionItem item, SavedStarGiftDocument doc, int? msgId) =>
        (!string.IsNullOrEmpty(item.Slug) && item.Slug == doc.UniqueSlug) ||
        (item.SavedId.HasValue && item.SavedId == doc.RandomId) ||
        (item.MsgId.HasValue && (item.MsgId == msgId || item.MsgId == doc.MessageId || item.MsgId == doc.LocalMsgId ||
                                 (doc.IsUnique && item.MsgId == doc.RandomId)));

    public static bool ItemEquals(StarGiftCollectionItem a, StarGiftCollectionItem b) =>
        (a.MsgId.HasValue && a.MsgId == b.MsgId) ||
        (a.SavedId.HasValue && a.SavedId == b.SavedId) ||
        (!string.IsNullOrEmpty(a.Slug) && a.Slug == b.Slug);

    /// <summary>
    /// <c>starGiftCollection.hash</c> changes whenever the title, icon or content changes; clients fold
    /// it into the <c>payments.getStarGiftCollections</c> hash.
    /// </summary>
    public static long ContentHash(StarGiftCollectionDocument doc, IDocument? icon)
    {
        var numbers = new List<long> { doc.CollectionId, StableStringHash(doc.Title), (icon as TDocument)?.Id ?? 0 };
        foreach (var item in doc.Items)
        {
            numbers.Add(item.MsgId ?? 0);
            numbers.Add(item.SavedId ?? 0);
            numbers.Add(item.Slug == null ? 0 : StableStringHash(item.Slug));
        }

        return VectorHashHelper.ComputeHash(numbers);
    }

    public static IStarGiftCollection ToTl(StarGiftCollectionDocument doc, IDocument? icon) => new TStarGiftCollection
    {
        CollectionId = doc.CollectionId,
        Title = doc.Title,
        Icon = icon,
        GiftsCount = doc.Items.Count,
        Hash = ContentHash(doc, icon)
    };

    /// <summary>Hash of the collection list, as clients compute it: the <c>hash</c> fields in order.</summary>
    public static long ListHash(IEnumerable<IStarGiftCollection> collections) =>
        VectorHashHelper.ComputeHash(collections.OfType<TStarGiftCollection>().Select(c => c.Hash));

    public static long StableStringHash(string value)
    {
        unchecked
        {
            var hash = 1469598103934665603UL;
            foreach (var ch in value)
            {
                hash ^= ch;
                hash *= 1099511628211UL;
            }

            return (long)(hash & 0x7FFFFFFFFFFFFFFF);
        }
    }
}
