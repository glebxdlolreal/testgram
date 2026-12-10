namespace MyTelegram.Messenger.Services.WebPages;

/// <summary>
/// Resolves internal Telegram deep links matching the server's configured <c>App:JoinChatDomain</c>
/// directly against local services and MongoDB (channels, supergroups, users, bots, invites,
/// messages, albums, collectible NFT gifts, collections, auctions, sticker/emoji packs, stories,
/// story albums, themes, wallpapers, shared folders, boosts, calls, giftcodes, Mini Apps, etc.).
/// </summary>
public interface ITelegramLinkWebPageResolver
{
    /// <summary>
    /// Returns true when <paramref name="normalizedUrl"/> belongs to the configured
    /// <c>App:JoinChatDomain</c> (exact host or <c>&lt;username&gt;.&lt;host&gt;</c> subdomain).
    /// Internal links are exclusively owned by this resolver and must never fall through to HTTP scraping.
    /// </summary>
    bool IsInternalTelegramLink(string normalizedUrl);

    /// <summary>
    /// Extracts a schemeless candidate URL targeting the configured <c>App:JoinChatDomain</c>
    /// when standard TLD-based URL detection might skip non-public TLDs (e.g. <c>.local</c>).
    /// </summary>
    (int Offset, string RawUrl)? TryFindConfiguredDomainUrl(string text);

    /// <summary>
    /// Resolves an internal deep link into a <see cref="Schema.TWebPage"/> or
    /// <see cref="TWebPageNotModified"/> (when <paramref name="hash"/> matches), or <c>null</c>
    /// if the target entity does not exist, is inaccessible to <paramref name="userId"/>, or is not previewable.
    /// </summary>
    Task<MyTelegram.Schema.IWebPage?> ResolveAsync(
        string normalizedUrl,
        int hash = 0,
        long userId = 0,
        CancellationToken cancellationToken = default);
}
