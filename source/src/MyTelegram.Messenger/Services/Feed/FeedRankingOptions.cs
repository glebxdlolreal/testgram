namespace MyTelegram.Messenger.Services.FeedRanking;

/// <summary>
/// Tunable server-side heuristics for the personalized feed. These values are empirical and are
/// deliberately kept outside the handler so deployments can bind them from configuration.
/// </summary>
public sealed class FeedRankingOptions
{
    public int MinTextLength { get; set; } = 40;
    public int MinAgeSeconds { get; set; } = 5400;
    public int MaxAgeSeconds { get; set; } = 7 * 24 * 60 * 60;
    public double LengthWeight { get; set; } = 3.0;
    public double FreshnessWeight { get; set; } = 2.0;
    public double ReachWeight { get; set; } = 2.0;
    public double MediaWeight { get; set; } = 0.15;
    public double ParagraphWeight { get; set; } = 0.35;
    public double ExternalLinkPenalty { get; set; } = 0.30;
    public double RepostPenalty { get; set; } = 0.24;
    public double AdvertisementPenalty { get; set; } = 0.26;
    public double EventPenalty { get; set; } = 0.30;
    public double InterestWeight { get; set; } = 1.25;
    public double LikeBoost { get; set; } = 1.0;
    public double OpenBoost { get; set; } = 0.35;
    public double DislikePenalty { get; set; } = 1.5;
    public int EventWindowDays { get; set; } = 30;
    public double NeighbourOpenBoost { get; set; } = 0.15;
    public int MaxPostsPerChannelPerPage { get; set; } = 2;
    public double FreshFallbackWeight { get; set; } = 0.35;
}
