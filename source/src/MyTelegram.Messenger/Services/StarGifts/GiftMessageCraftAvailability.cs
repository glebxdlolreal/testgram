using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.StarGifts;

internal static class GiftMessageCraftAvailability
{
    // History stores a snapshot. Models can be imported or removed after the message was sent.
    internal static async Task ApplyAsync(IMongoDatabase db, IEnumerable<IMessage> messages)
    {
        var notices = messages.OfType<TMessageService>()
            .Where(m => m.Action is TMessageActionStarGiftUnique { Gift: TStarGiftUnique })
            .ToArray();
        if (notices.Length == 0) return;

        var slugs = notices.Select(m => ((TStarGiftUnique)((TMessageActionStarGiftUnique)m.Action).Gift).Slug)
            .Distinct().ToArray();
        var gifts = await db.GetCollection<UniqueStarGiftDocument>("unique-star-gifts")
            .Find(Builders<UniqueStarGiftDocument>.Filter.In(g => g.Slug, slugs)).ToListAsync();
        await UpgradeAttributeHelper.ApplyCraftAvailabilityAsync(db, gifts);
        var current = gifts.ToLookup(g => g.Slug);
        foreach (var message in notices)
        {
            var action = (TMessageActionStarGiftUnique)message.Action;
            var snapshot = (TStarGiftUnique)action.Gift;
            var gift = current[snapshot.Slug].FirstOrDefault(g => g.UniqueId == snapshot.Id && g.GiftId == snapshot.GiftId);
            int? craftAt = gift != null && snapshot is { OwnerId: TPeerUser owner, Burned: false, Crafted: false }
                && owner.UserId == gift.OwnerUserId ? UniqueStarGiftHelper.CanCraftAt(gift) : null;
            int? chance = craftAt.HasValue ? UniqueStarGiftHelper.CraftChance(gift!) : null;
            if (action.CanCraftAt == craftAt && snapshot.CraftChancePermille == chance) continue;

            var copy = action.ToBytes().ToTObject<TMessageActionStarGiftUnique>()!;
            copy.CanCraftAt = craftAt;
            ((TStarGiftUnique)copy.Gift).CraftChancePermille = chance;
            message.Action = copy;
        }
    }
}
