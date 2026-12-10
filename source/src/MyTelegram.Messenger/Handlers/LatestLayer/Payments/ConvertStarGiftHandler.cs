using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Turn a received gift into <c>convert_stars</c> Stars, permanently. Only regular gifts received less
/// than <c>stargifts_convert_period_max</c> seconds ago qualify; a channel's gift pays into the
/// channel's Stars revenue.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.convertStarGift"/> </c></para>
/// </summary>
internal sealed class ConvertStarGiftHandler(
    IMongoDatabase mongoDatabase,
    IObjectMessageSender objectMessageSender,
    IQueryProcessor queryProcessor,
    IStarGiftAccessService access,
    IStarGiftMessageService messages,
    IAppConfigHelper? appConfigHelper = null) : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestConvertStarGift, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestConvertStarGift obj)
    {
        var (gift, owner) = await access.ResolveSavedAsync(input, obj.Stargift);

        if (gift.IsUnique)
        {
            RpcErrors.RpcErrors400.StargiftAlreadyUpgraded.ThrowRpcError();
        }

        if (gift.Converted || gift.ConvertStars <= 0 || gift.IsAuction)
        {
            RpcErrors.RpcErrors400.StargiftAlreadyConverted.ThrowRpcError();
        }

        if (DateTime.UtcNow.ToTimestamp() - gift.Date > StarGiftLimits.GetConvertPeriodMax(appConfigHelper))
        {
            StarGiftErrors.Throw("STARGIFT_CONVERT_TOO_OLD");
        }

        // Claim the gift atomically so two concurrent conversions cannot both pay out.
        var claimed = await mongoDatabase.GetCollection<SavedStarGiftDocument>("saved-star-gifts").FindOneAndUpdateAsync(
            Builders<SavedStarGiftDocument>.Filter.Eq(d => d.Id, gift.Id) & Builders<SavedStarGiftDocument>.Filter.Ne(d => d.Converted, true),
            Builders<SavedStarGiftDocument>.Update.Set(d => d.Converted, true).Set(d => d.Saved, false).Set(d => d.PinnedToTop, false).Set(d => d.PinnedOrder, 0));
        if (claimed == null)
        {
            RpcErrors.RpcErrors400.StargiftAlreadyConverted.ThrowRpcError();
        }

        if (owner.IsChannel)
        {
            await ChannelRevenueHelper.CreditAsync(mongoDatabase, owner.ChannelId, ChannelRevenueHelper.StarsCurrency,
                gift.ConvertStars, sourceUserId: gift.FromUserId > 0 ? gift.FromUserId : null, title: "Gift conversion");
            var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(owner.ChannelId));
            if (channel != null)
            {
                await BalancePushHelper.PushChannelRevenueStatusAsync(objectMessageSender, mongoDatabase,
                    channel, ChannelRevenueHelper.StarsCurrency);
            }
        }
        else
        {
            await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, input.UserId, gift.ConvertStars);
            await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, input.UserId, gift.ConvertStars, gift: true,
                peerUserId: gift.FromUserId > 0 ? gift.FromUserId : null, title: "Gift conversion");
            await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, input.UserId);
        }

        await messages.UpdateActionAsync(gift, action =>
        {
            if (action is not TMessageActionStarGift a || a.Converted) return null;
            a.Converted = true;
            a.Saved = false;
            a.CanUpgrade = false;
            a.PrepaidUpgradeHash = null;
            return a;
        });

        return new TBoolTrue();
    }
}
