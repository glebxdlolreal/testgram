using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Display or hide a received gift on the owner's profile, keeping the gift service message in sync.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.saveStarGift"/> </c></para>
/// </summary>
internal sealed class SaveStarGiftHandler(
    IMongoDatabase mongoDatabase,
    IStarGiftAccessService access,
    IStarGiftMessageService messages) : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestSaveStarGift, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestSaveStarGift obj)
    {
        var (gift, _) = await access.ResolveSavedAsync(input, obj.Stargift);
        var saved = !obj.Unsave;
        if (gift.Saved == saved)
        {
            return new TBoolTrue();
        }

        var update = Builders<SavedStarGiftDocument>.Update.Set(d => d.Saved, saved);
        if (!saved)
        {
            update = update.Set(d => d.PinnedToTop, false).Set(d => d.PinnedOrder, 0);
        }

        await mongoDatabase.GetCollection<SavedStarGiftDocument>("saved-star-gifts")
            .UpdateOneAsync(Builders<SavedStarGiftDocument>.Filter.Eq(d => d.Id, gift.Id), update);

        await messages.UpdateActionAsync(gift, action => action switch
        {
            TMessageActionStarGift a when a.Saved != saved => With(a, x => x.Saved = saved),
            TMessageActionStarGiftUnique u when u.Saved != saved => With(u, x => x.Saved = saved),
            _ => null
        });

        return new TBoolTrue();
    }

    private static T With<T>(T action, Action<T> change) where T : IMessageAction
    {
        change(action);
        return action;
    }
}
