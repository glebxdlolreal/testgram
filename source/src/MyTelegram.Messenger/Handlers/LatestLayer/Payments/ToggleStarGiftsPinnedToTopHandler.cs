using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Set the gifts pinned on top of a profile, in the given order, up to <c>stargifts_pinned_to_top_limit</c>.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.toggleStarGiftsPinnedToTop"/> </c></para>
/// </summary>
internal sealed class ToggleStarGiftsPinnedToTopHandler(IMongoDatabase mongoDatabase, IStarGiftAccessService access, IAppConfigHelper? appConfigHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestToggleStarGiftsPinnedToTop, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestToggleStarGiftsPinnedToTop obj)
    {
        var owner = await access.ResolveOwnerAsync(input, obj.Peer);
        if (!owner.CanManage)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (obj.Stargift.Count > StarGiftLimits.GetPinnedToTopLimit(appConfigHelper))
        {
            StarGiftErrors.Throw("STARGIFT_PINNED_TOO_MANY");
        }

        var pinned = new List<SavedStarGiftDocument>();
        foreach (var inputGift in obj.Stargift)
        {
            var (gift, giftOwner) = await access.ResolveSavedAsync(input, inputGift);
            if (giftOwner.UserId != owner.UserId || giftOwner.ChannelId != owner.ChannelId)
            {
                StarGiftErrors.OwnerInvalid();
            }

            if (pinned.All(p => p.Id != gift.Id)) pinned.Add(gift);
        }

        var col = mongoDatabase.GetCollection<SavedStarGiftDocument>("saved-star-gifts");
        await col.UpdateManyAsync(owner.SavedFilter & Builders<SavedStarGiftDocument>.Filter.Eq(d => d.PinnedToTop, true),
            Builders<SavedStarGiftDocument>.Update.Set(d => d.PinnedToTop, false).Set(d => d.PinnedOrder, 0));
        for (var i = 0; i < pinned.Count; i++)
        {
            // A pinned gift is necessarily displayed on the profile.
            await col.UpdateOneAsync(Builders<SavedStarGiftDocument>.Filter.Eq(d => d.Id, pinned[i].Id),
                Builders<SavedStarGiftDocument>.Update.Set(d => d.PinnedToTop, true).Set(d => d.PinnedOrder, i).Set(d => d.Saved, true));
        }

        return new TBoolTrue();
    }
}
