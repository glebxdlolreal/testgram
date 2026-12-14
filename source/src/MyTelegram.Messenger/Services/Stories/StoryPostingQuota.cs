using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Stories;

internal static class StoryPostingQuota
{
    // Deleted stories free an active slot, but still count as sends in the rolling windows.
    public static async Task<int> RemainingAsync(IMongoCollection<StoryDocument> stories, IStoryConfigProvider config,
        long owner, bool premium, long now)
    {
        var suffix = premium ? "premium" : "default";
        var active = config.GetExpiringLimit(premium);
        var weekly = config.GetInt("stories_sent_weekly_limit_" + suffix, premium ? 700 : 3);
        var monthly = config.GetInt("stories_sent_monthly_limit_" + suffix, premium ? 3000 : 10);
        if (active <= 0 || weekly <= 0 || monthly <= 0) return 0;

        var week = now - 7 * 86400;
        var month = now - 30 * 86400;
        var counts = await stories.Aggregate()
            .Match(s => s.OwnerPeerId == owner && s.OwnerPeerType == StoryHelper.PeerTypeUser &&
                        (s.Date > month || (!s.Deleted && s.ExpireDate >= now)))
            .Group(s => s.OwnerPeerId, g => new
            {
                Active = g.Sum(s => !s.Deleted && s.ExpireDate >= now ? 1 : 0),
                Weekly = g.Sum(s => s.Date > week ? 1 : 0),
                Monthly = g.Sum(s => s.Date > month ? 1 : 0)
            }).FirstOrDefaultAsync();
        return Math.Max(0, Math.Min(active - (counts?.Active ?? 0),
            Math.Min(weekly - (counts?.Weekly ?? 0), monthly - (counts?.Monthly ?? 0))));
    }
}
