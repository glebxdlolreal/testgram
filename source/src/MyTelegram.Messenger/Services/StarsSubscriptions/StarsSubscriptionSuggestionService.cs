using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;

namespace MyTelegram.Messenger.Services.StarsSubscriptions;

/// <summary>
/// The <c>STARS_SUBSCRIPTION_LOW_BALANCE</c> suggestion: "when we get close to the end of the subscription
/// period of one or more active subscriptions, and the current Telegram Star balance is not high enough
/// to auto-renew at least one of them". Clicking it makes the client call
/// <c>payments.getStarsSubscriptions(missing_balance)</c>, which lists exactly the same subscriptions.
/// See https://corefork.telegram.org/api/subscriptions#managing-subscriptions
/// </summary>
public interface IStarsSubscriptionSuggestionService
{
    /// <summary>True when the suggestion is pending for <paramref name="userId"/> and was not dismissed.</summary>
    Task<bool> IsLowBalancePendingAsync(long userId);
}

public class StarsSubscriptionSuggestionService(
    IMongoDatabase database,
    IStarsSubscriptionService starsSubscriptionService,
    IDismissedSuggestionAppService dismissedSuggestionAppService)
    : IStarsSubscriptionSuggestionService, ITransientDependency
{
    public const string LowBalanceSuggestion = "STARS_SUBSCRIPTION_LOW_BALANCE";

    public async Task<bool> IsLowBalancePendingAsync(long userId)
    {
        if (userId == 0)
        {
            return false;
        }

        var subscriptions = await starsSubscriptionService.GetSubscriptionsAsync(userId);
        if (subscriptions.Count == 0)
        {
            return false;
        }

        var balance = await StarsBalanceHelper.GetBalanceAsync(database, userId);
        var shortfall = StarsSubscriptionService.GetShortfall(subscriptions, balance, DateTime.UtcNow.ToTimestamp());
        if (shortfall.Ids.Count == 0)
        {
            return false;
        }

        return !(await dismissedSuggestionAppService.GetDismissedAsync(userId)).Contains(LowBalanceSuggestion);
    }
}
