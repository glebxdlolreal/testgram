namespace MyTelegram.Messenger.Services.FeedCatalog;

/// <summary>
/// Layer 233 interest catalogue supplied by the user from the feed.getInterestCategories response
/// fixture. Emoji are wire strings; no custom-emoji document IDs were present in that source.
/// </summary>
internal static class FeedInterestCatalog
{
    public static readonly IReadOnlyList<MyTelegram.Schema.Feed.IInterestCategory> Categories =
    [
        new MyTelegram.Schema.Feed.TInterestCategory { Id = 1, Title = "AI", Emoji = "🤖" },
        new MyTelegram.Schema.Feed.TInterestCategory { Id = 2, Title = "Crypto", Emoji = "💎" },
        new MyTelegram.Schema.Feed.TInterestCategory { Id = 3, Title = "Biotech", Emoji = "🧬" },
        new MyTelegram.Schema.Feed.TInterestCategory { Id = 4, Title = "Games", Emoji = "🕹" },
        new MyTelegram.Schema.Feed.TInterestCategory { Id = 5, Title = "Sport", Emoji = "⚽️" },
        new MyTelegram.Schema.Feed.TInterestCategory { Id = 6, Title = "Health", Emoji = "❤️" },
        new MyTelegram.Schema.Feed.TInterestCategory { Id = 7, Title = "Psychology", Emoji = "🧠" },
        new MyTelegram.Schema.Feed.TInterestCategory { Id = 8, Title = "Politics", Emoji = "🏛" },
        new MyTelegram.Schema.Feed.TInterestCategory { Id = 9, Title = "Inspiration", Emoji = "✨" }
    ];

    public static HashSet<int> Ids { get; } = Categories.Select(category => category.Id).ToHashSet();
}
