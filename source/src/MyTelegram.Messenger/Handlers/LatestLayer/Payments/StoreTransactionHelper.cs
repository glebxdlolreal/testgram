using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// The half of an app store purchase that is the same whether the receipt came from the App Store or
/// from Play: turning a verified purchase into a Stars balance.
/// </summary>
/// <remarks>
/// See https://corefork.telegram.org/method/payments.assignAppStoreTransaction and
/// https://corefork.telegram.org/method/payments.assignPlayMarketTransaction
/// </remarks>
public static class StoreTransactionHelper
{
    public static async Task CreditStarsAsync(
        IMongoDatabase mongoDatabase,
        IObjectMessageSender objectMessageSender,
        long userId,
        long stars,
        string title,
        string? peerKind = null)
    {
        await StarsBalanceHelper.AddBalanceAsync(mongoDatabase, userId, stars);
        // The counterparty of a top-up is the store it was bought through (starsTransactionPeerAppStore /
        // PlayMarket / PremiumBot), not an unsupported peer.
        await StarsBalanceHelper.AddTransactionAsync(mongoDatabase, userId, stars, title: title, peerKind: peerKind);
        await BalancePushHelper.PushStarsBalanceAsync(objectMessageSender, mongoDatabase, userId);
    }

    public static string? PeerKindFor(string platform) => platform switch
    {
        "appstore" => StarsTransactionPeerKind.AppStore,
        "playmarket" => StarsTransactionPeerKind.PlayMarket,
        "stripe" => StarsTransactionPeerKind.PremiumBot,
        _ => null
    };

    public static TUpdates EmptyUpdates() => new()
    {
        Updates = new TVector<IUpdate>(),
        Users = new TVector<IUser>(),
        Chats = new TVector<IChat>(),
        Date = DateTime.UtcNow.ToTimestamp(),
        Seq = 0
    };
}
