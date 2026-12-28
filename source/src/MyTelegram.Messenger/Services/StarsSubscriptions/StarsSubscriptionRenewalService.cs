using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Localization;
using MyTelegram.Messenger.Services.Payments;

namespace MyTelegram.Messenger.Services.StarsSubscriptions;

public interface IStarsSubscriptionRenewalService
{
    /// <summary>
    /// Runs one renewal pass: warns about subscriptions that are about to renew without enough
    /// stars on the balance, and charges the ones whose period has run out. Returns how many
    /// subscriptions were looked at.
    /// </summary>
    Task<int> ProcessDueSubscriptionsAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Auto-renewal of Telegram Star subscriptions, to channels (paid invite links) and to bots
/// (subscription invoices), the service notifications the user gets about channel ones, and the
/// removal of subscribers whose channel subscription lapsed.
/// See https://corefork.telegram.org/api/subscriptions
/// </summary>
public class StarsSubscriptionRenewalService(
    IMongoDatabase database,
    IStarsSubscriptionService starsSubscriptionService,
    IBotInvoicePaymentService botInvoicePaymentService,
    IMessageAppService messageAppService,
    IUserLanguageResolver userLanguageResolver,
    IQueryProcessor queryProcessor,
    ICommandBus commandBus,
    ILogger<StarsSubscriptionRenewalService> logger) : IStarsSubscriptionRenewalService, ITransientDependency
{
    /// <summary>
    /// How long before a renewal the user is told that their balance will not cover it.
    /// </summary>
    public const int WarningLeadTime = StarsSubscriptionService.ExpiringLeadTime;

    /// <summary>
    /// How long after the period ran out renewal keeps being retried, so a user who tops up late
    /// still keeps the subscription instead of having to buy it again.
    /// </summary>
    public const int RenewalRetryWindow = StarsSubscriptionService.RenewalRetryWindow;

    /// <summary>How long a worker holds the right to charge one period.</summary>
    private const int RenewalLease = 60;

    private const int BatchSize = 200;

    /// <summary>Periods the "next 12 months" top-up button pays for.</summary>
    private const int AdvancePeriods = 12;

    public async Task<int> ProcessDueSubscriptionsAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow.ToTimestamp();
        var subscriptions = await starsSubscriptionService.GetRenewableAsync(now - RenewalRetryWindow,
            now + WarningLeadTime, BatchSize);

        foreach (var subscription in subscriptions)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (subscription.UntilDate > now)
                {
                    await WarnIfBalanceTooLowAsync(subscription);
                }
                else if (subscription.Bot)
                {
                    await RenewBotAsync(subscription, now);
                }
                else
                {
                    await RenewAsync(subscription, now);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to process star subscription {SubscriptionId}", subscription.Id);
            }
        }

        var lapsed = await starsSubscriptionService.GetLapsedChannelSubscriptionsAsync(now, RenewalRetryWindow, BatchSize);
        foreach (var subscription in lapsed)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await RemoveLapsedSubscriberAsync(subscription);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to end lapsed star subscription {SubscriptionId}", subscription.Id);
            }
        }

        return subscriptions.Count + lapsed.Count;
    }

    /// <summary>
    /// The warning is sent once per period: <c>LowBalanceWarningUntilDate</c> tracks the period it
    /// was sent for, and a successful charge resets it together with the rest of the document.
    /// Bot subscriptions get no service message — the bot talks to its own subscribers; the
    /// <c>STARS_SUBSCRIPTION_LOW_BALANCE</c> suggestion covers both kinds.
    /// </summary>
    private async Task WarnIfBalanceTooLowAsync(StarsSubscriptionDocument subscription)
    {
        if (subscription.Bot || subscription.LowBalanceWarningUntilDate == subscription.UntilDate)
        {
            return;
        }

        var balance = await StarsBalanceHelper.GetBalanceAsync(database, subscription.UserId);
        if (balance >= subscription.Amount)
        {
            return;
        }

        var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(subscription.PeerId));
        if (channel == null)
        {
            return;
        }

        var language = await userLanguageResolver.GetLanguageAsync(subscription.UserId);
        var message = ServerTexts.StarsSubscriptionLowBalance(language,
            channel.Title,
            subscription.UntilDate,
            balance,
            subscription.Amount);

        await SendServiceMessageAsync(subscription.UserId, message, BuildTopupMarkup(language, subscription));
        await starsSubscriptionService.MarkLowBalanceWarningSentAsync(subscription.Id, subscription.UntilDate);

        logger.LogInformation(
            "Warned user {UserId} about a star subscription to channel {ChannelId} renewing at {UntilDate}",
            subscription.UserId, subscription.PeerId, subscription.UntilDate);
    }

    private async Task RenewBotAsync(StarsSubscriptionDocument subscription, int now)
    {
        if (!await starsSubscriptionService.TryClaimRenewalAsync(subscription.Id, subscription.UntilDate, now,
                RenewalLease))
        {
            return;
        }

        var result = await botInvoicePaymentService.RenewSubscriptionAsync(subscription);
        if (result == BotRenewalResult.InsufficientBalance)
        {
            // Retried on every pass of the retry window; logged once per period.
            if (subscription.RenewalFailedUntilDate != subscription.UntilDate)
            {
                await starsSubscriptionService.MarkRenewalFailureReportedAsync(subscription.Id, subscription.UntilDate);
                logger.LogInformation(
                    "Bot star subscription {SubscriptionId} could not be renewed: balance below {Amount}",
                    subscription.Id, subscription.Amount);
            }
        }
    }

    private async Task RenewAsync(StarsSubscriptionDocument subscription, int now)
    {
        var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(subscription.PeerId));
        if (channel == null)
        {
            return;
        }

        if (!await starsSubscriptionService.TryClaimRenewalAsync(subscription.Id, subscription.UntilDate, now,
                RenewalLease))
        {
            return;
        }

        var renewed = await starsSubscriptionService.ChargeAsync(subscription.UserId,
            subscription.PeerId,
            subscription.InviteHash,
            subscription.Period,
            subscription.Amount,
            channel.Title);

        var language = await userLanguageResolver.GetLanguageAsync(subscription.UserId);

        if (renewed == null)
        {
            // The balance is still too low. The subscription is left as it is, so it renews by
            // itself once the user tops up within the retry window, and the failure is reported
            // only once per period.
            if (subscription.RenewalFailedUntilDate != subscription.UntilDate)
            {
                await SendServiceMessageAsync(subscription.UserId,
                    ServerTexts.StarsSubscriptionExtendFailed(language, channel.Title, subscription.Amount),
                    BuildTopupMarkup(language, subscription));
                await starsSubscriptionService.MarkRenewalFailureReportedAsync(subscription.Id, subscription.UntilDate);
            }

            logger.LogInformation(
                "Star subscription {SubscriptionId} could not be renewed: balance below {Amount}",
                subscription.Id, subscription.Amount);

            return;
        }

        await ExtendMembershipAsync(subscription.UserId, subscription.PeerId, renewed.UntilDate);

        await SendServiceMessageAsync(subscription.UserId,
            ServerTexts.StarsSubscriptionExtended(language, channel.Title, subscription.Amount, renewed.UntilDate),
            replyMarkup: null);

        logger.LogInformation(
            "Renewed star subscription {SubscriptionId} for {Amount} stars, next renewal at {UntilDate}",
            subscription.Id, subscription.Amount, renewed.UntilDate);
    }

    /// <summary>
    /// A subscription pays "to gain and maintain access to the channel": once the paid period is over
    /// and will not be renewed (renewal off, or the retry window ran out), the subscriber leaves the
    /// channel. It is a plain leave, not a ban — paying through the link again lets them back in.
    /// Owners and admins keep their seat. See https://corefork.telegram.org/api/subscriptions#channel-subscriptions
    /// </summary>
    private async Task RemoveLapsedSubscriberAsync(StarsSubscriptionDocument subscription)
    {
        var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(subscription.PeerId));
        var member = await queryProcessor.ProcessAsync(
            new GetChannelMemberByUserIdQuery(subscription.PeerId, subscription.UserId));
        var isStaff = channel != null &&
                      (channel.CreatorId == subscription.UserId ||
                       channel.AdminList.Any(p => p.UserId == subscription.UserId));

        if (channel != null && member is { Left: false, Kicked: false } && !isStaff)
        {
            await commandBus.PublishAsync(new LeaveChannelCommand(
                ChannelMemberId.Create(subscription.PeerId, subscription.UserId),
                BuildRequestInfo(subscription.UserId),
                subscription.PeerId,
                subscription.UserId,
                !channel.IsMonoforum));

            logger.LogInformation(
                "Star subscription {SubscriptionId} lapsed at {UntilDate}: user {UserId} left channel {ChannelId}",
                subscription.Id, subscription.UntilDate, subscription.UserId, subscription.PeerId);
        }

        await starsSubscriptionService.MarkLapseHandledAsync(subscription.Id, subscription.UntilDate);
    }

    private static MyTelegram.Schema.IChannelParticipant BuildSubscriptionParticipant(
        long userId,
        int date,
        int? subscriptionUntilDate)
    {
        return new MyTelegram.Schema.TChannelParticipant
        {
            UserId = userId,
            Date = date,
            SubscriptionUntilDate = subscriptionUntilDate
        };
    }

    /// <summary>
    /// Keeps <c>channel.subscription_until_date</c> in step with the subscription. A user who has
    /// left the channel keeps the subscription (they can re-join through
    /// <c>payments.fulfillStarsSubscription</c>), so there is nothing to update for them.
    /// </summary>
    private async Task ExtendMembershipAsync(long userId, long channelId, int untilDate)
    {
        var member = await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(channelId, userId));
        if (member is not { Left: false, Kicked: false })
        {
            return;
        }

        // Reported in the admin log under the sub_extend filter, so admins see who kept their
        // paid subscription. See https://corefork.telegram.org/api/recent-actions
        await AdminLogHelper.LogParticipantSubExtend(database, channelId, userId,
            BuildSubscriptionParticipant(userId, member.Date, member.SubscriptionUntilDate),
            BuildSubscriptionParticipant(userId, member.Date, untilDate));

        var command = new ExtendChannelMemberSubscriptionCommand(
            ChannelMemberId.Create(channelId, userId),
            BuildRequestInfo(userId),
            channelId,
            userId,
            untilDate);
        await commandBus.PublishAsync(command);
    }

    private Task SendServiceMessageAsync(long userId, string message, IReplyMarkup? replyMarkup)
    {
        var sendInput = new SendMessageInput(
            BuildRequestInfo(MyTelegramConsts.NotificationServiceUserId),
            MyTelegramConsts.NotificationServiceUserId,
            new Peer(PeerType.User, userId),
            message,
            Random.Shared.NextInt64(),
            replyMarkup: replyMarkup);

        return messageAppService.SendMessageAsync([sendInput]);
    }

    /// <summary>
    /// Star top-up deep links, as understood by the official clients: the client opens the top-up
    /// form for at least <c>balance</c> stars and labels it with <c>purpose</c>.
    /// See https://corefork.telegram.org/api/links#stars-topup-links
    /// </summary>
    public static IReplyMarkup BuildTopupMarkup(string language, StarsSubscriptionDocument subscription)
    {
        var rows = new TVector<IKeyboardInlineButtonRow>
        {
            new TKeyboardInlineButtonRow
            {
                Buttons = new TVector<IKeyboardInlineButton>(new TKeyboardInlineButton
                {
                    Text = ServerTexts.StarsTopupButton(language),
                    Type = new TInlineButtonTypeUrl
                    {
                        Url = $"tg://stars_topup?balance={subscription.Amount}&purpose=subs"
                    }
                })
            }
        };

        // Paying a year ahead only makes sense for the monthly period the paid links use; any other
        // period has no "12 months" price to offer.
        if (subscription.Period == ChatInviteSubscriptionPricing.MonthlyPeriod)
        {
            rows.Add(new TKeyboardInlineButtonRow
            {
                Buttons = new TVector<IKeyboardInlineButton>(new TKeyboardInlineButton
                {
                    Text = ServerTexts.StarsTopupYearButton(language),
                    Type = new TInlineButtonTypeUrl
                    {
                        Url =
                            $"tg://stars_topup?balance={subscription.Amount * AdvancePeriods}&purpose=subadvance12"
                    }
                })
            });
        }

        return new TReplyInlineMarkup { Rows = rows };
    }

    private static RequestInfo BuildRequestInfo(long userId) => StarsSubscriptionJoinUpdates.Detached(RequestInfo.Empty with
    {
        UserId = userId,
        Layer = MyTelegramConsts.Layer,
        Date = DateTime.UtcNow.ToTimestamp(),
        DeviceType = DeviceType.Android
    });
}
