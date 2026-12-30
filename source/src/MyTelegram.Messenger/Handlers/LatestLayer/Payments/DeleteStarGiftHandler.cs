using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.Themes;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>See https://corefork.telegram.org/method/payments.deleteStarGift</summary>
internal sealed class DeleteStarGiftHandler(IMongoDatabase database, IStarGiftAccessService access,
    IChatThemeService themes) : RpcResultObjectHandler<RequestDeleteStarGift, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestDeleteStarGift obj)
    {
        var (gift, owner) = await access.ResolveSavedAsync(input, obj.Stargift);
        if (!owner.CanManage) StarGiftErrors.OwnerInvalid();
        if (gift.Converted) StarGiftErrors.NotFound();

        var slug = gift.UniqueSlug;
        if (gift.IsUnique)
        {
            if (string.IsNullOrEmpty(slug)) StarGiftErrors.NotFound();
            var result = await database.GetCollection<UniqueStarGiftDocument>("unique-star-gifts")
                .UpdateOneAsync(UniqueStarGiftDocument.Unlisted & Builders<UniqueStarGiftDocument>.Filter.Where(
                    g => g.Slug == slug && !g.Burned && g.OwnerUserId == gift.OwnerUserId &&
                    g.OwnerChannelId == gift.OwnerChannelId && g.NftOwnerAddress == null && g.NftJob == null),
                    Builders<UniqueStarGiftDocument>.Update.Set(g => g.Burned, true));
            if (result.ModifiedCount != 1) StarGiftErrors.NotFound();
            await themes.ClearGiftThemeForGiftAsync(slug!);
            await database.GetCollection<BsonDocument>("share_themes")
                .DeleteManyAsync(Builders<BsonDocument>.Filter.Eq("GiftSlug", slug));
        }

        var removed = await database.GetCollection<SavedStarGiftDocument>("saved-star-gifts")
            .DeleteOneAsync(g => g.Id == gift.Id && g.OwnerUserId == gift.OwnerUserId &&
                g.OwnerChannelId == gift.OwnerChannelId && g.IsUnique == gift.IsUnique && !g.Converted);
        if (removed.DeletedCount != 1) StarGiftErrors.NotFound();
        var messageIds = new[] { gift.MessageId, gift.LocalMsgId }.Where(id => id > 0).ToArray();
        await database.GetCollection<StarGiftCollectionDocument>("star-gift-collections")
            .UpdateManyAsync(owner.CollectionFilter, Builders<StarGiftCollectionDocument>.Update.PullFilter(
                c => c.Items, i => (slug != null && i.Slug == slug) ||
                    (gift.OwnerChannelId != 0 && i.SavedId == gift.RandomId) ||
                    (gift.OwnerChannelId == 0 && i.MsgId.HasValue && messageIds.Contains(i.MsgId.Value))));
        return new TBoolTrue();
    }
}
