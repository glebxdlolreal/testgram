using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Payments;
using MyTelegram.Messenger.Services.Stats;
using MyTelegram.Messenger.Services.Stats.Ingestion;

namespace MyTelegram.Messenger.Services.ActionBar;

/// <summary>
/// Connects unique sponsored message views (<c>messages.viewSponsoredMessage</c>) to:
/// <list type="number">
/// <item>Hourly ad impression counts in <see cref="IMetricsStore"/> (<c>top_hours_graph</c> of
/// <c>payments.getStarsRevenueStats(ton=true)</c>), and</item>
/// <item>50% ad revenue share payouts in nanograms TON to the displaying broadcast channel or bot,
/// followed by a realtime <c>updateStarsRevenueStatus</c> push.</item>
/// </list>
/// See https://corefork.telegram.org/api/revenue
/// </summary>
public interface ISponsoredAdRevenueService
{
    Task RecordImpressionAndRevenueAsync(long viewerUserId, byte[] randomId, SponsoredAdResolution ad, int date);
}

public sealed class SponsoredAdRevenueService(
    ISponsoredMessagesService sponsoredMessagesService,
    IMetricsStore metricsStore,
    IMongoDatabase mongoDatabase,
    IChannelAppService channelAppService,
    IUserAppService userAppService,
    IObjectMessageSender objectMessageSender,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options)
    : ISponsoredAdRevenueService, ITransientDependency
{
    public async Task RecordImpressionAndRevenueAsync(
        long viewerUserId,
        byte[] randomId,
        SponsoredAdResolution ad,
        int date)
    {
        if (ad.Kind == SponsoredAdKind.Peer)
        {
            return;
        }

        var targetPeerType = ad.TargetPeerType;
        var targetPeerId = ad.TargetPeerId;
        if (targetPeerId <= 0 && ad.Kind == SponsoredAdKind.Message)
        {
            var delivered = await sponsoredMessagesService.ResolveDeliveryPeerAsync(viewerUserId, randomId);
            if (delivered != null)
            {
                targetPeerType = delivered.PeerType;
                targetPeerId = delivered.PeerId;
            }
        }

        if (targetPeerId <= 0)
        {
            return;
        }

        var utcDay = StatsIngestionTime.ToUtcDay(date);
        var utcHour = DateTimeOffset.FromUnixTimeSeconds(date).UtcDateTime.Hour.ToString();
        var withdrawalEnabled = ChannelRevenueHelper.IsWithdrawalEnabled(options.CurrentValue.Stars);

        if (targetPeerType == PeerType.Channel)
        {
            var channel = await channelAppService.GetAsync((long?)targetPeerId);
            if (channel == null || channel.IsDeleted || !channel.Broadcast || channel.IsMonoforum || channel.RestrictedSponsored)
            {
                return;
            }

            await metricsStore.RecordAsync(
                new StatsEntityKey(StatsEntityType.Channel, targetPeerId, 0),
                StatsMetricNames.AdImpressionsByHour,
                utcDay,
                1,
                new Dictionary<string, long> { [utcHour] = 1 });

            if (ad.OwnerSharePerViewNanos > 0)
            {
                await ChannelRevenueHelper.CreditAdProceedsAsync(
                    mongoDatabase, targetPeerId, ad.OwnerSharePerViewNanos, date);
                await BalancePushHelper.PushChannelRevenueStatusAsync(
                    objectMessageSender, mongoDatabase, channel, ChannelRevenueHelper.TonCurrency, withdrawalEnabled);
            }
        }
        else if (targetPeerType == PeerType.User)
        {
            var bot = await userAppService.GetAsync((long?)targetPeerId);
            if (bot == null || bot.IsDeleted == true || !bot.Bot)
            {
                return;
            }

            await metricsStore.RecordAsync(
                new StatsEntityKey(StatsEntityType.Bot, targetPeerId, 0),
                StatsMetricNames.AdImpressionsByHour,
                utcDay,
                1,
                new Dictionary<string, long> { [utcHour] = 1 });

            if (ad.OwnerSharePerViewNanos > 0)
            {
                await TonBalanceHelper.CreditAdProceedsAsync(
                    mongoDatabase, targetPeerId, ad.OwnerSharePerViewNanos, date);
                await BalancePushHelper.PushBotRevenueStatusAsync(
                    objectMessageSender, mongoDatabase, targetPeerId, ChannelRevenueHelper.TonCurrency, withdrawalEnabled);
            }
        }
    }
}
