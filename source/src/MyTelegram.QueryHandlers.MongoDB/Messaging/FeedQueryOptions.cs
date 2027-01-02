namespace MyTelegram.QueryHandlers.MongoDB.Messaging;

public sealed class FeedQueryOptions
{
    public int MaxForYouScan { get; set; } = 10_000;
    public int MaxOffsetScan { get; set; } = 10_000;
    public int HiddenChannelsLimit { get; set; } = 1_000;
    public int MaxActiveChannels { get; set; } = 1_000;
    public int MaxActiveChannelAgeSeconds { get; set; } = 7 * 24 * 60 * 60;
    public int MinActiveChannels { get; set; } = 3;
    public int AnchorBucketSeconds { get; set; } = 600;
    public bool SponsoredEnabled { get; set; }
    public int SponsoredMax { get; set; } = 1;
    public int SponsoredPostsBetween { get; set; } = 5;
    public int SponsoredCooldownSeconds { get; set; }
    public int SponsoredMaxPerHour { get; set; } = 3;
    public int SponsoredImpressionTtlDays { get; set; } = 30;
}
