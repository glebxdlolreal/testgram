using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Shared;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Business;
using MyTelegram.Messenger.Services.Contacts;
using MyTelegram.Messenger.Services.Giveaways;
using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Messenger.Services.Phone;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.Stickers;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Messenger.Services.Themes;
using MyTelegram.Messenger.Services.WallPapers;
using MyTelegram.Schema.Extensions;

namespace MyTelegram.Messenger.Services.WebPages;

/// <inheritdoc />
public sealed partial class TelegramLinkWebPageResolver(
    IOptionsMonitor<MyTelegramMessengerServerOptions> serverOptions,
    IOptionsMonitor<WebPageOptions> webPageOptions,
    IMongoDatabase mongoDatabase,
    IQueryProcessor queryProcessor,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IPhotoAppService photoAppService,
    ILayeredService<IPhotoConverter> layeredPhotoService,
    IPrivacyAppService privacyAppService,
    IMessageEncryptionHelper messageEncryptionHelper,
    IFileReferenceHelper fileReferenceHelper,
    IStickerSetStore stickerSetStore,
    IStickerSetMapper stickerSetMapper,
    IStoryAccessService storyAccessService,
    IStoryResponseBuilder storyResponseBuilder,
    IStoryAlbumService storyAlbumService,
    ICloudThemeService cloudThemeService,
    IWallPaperCatalog wallPaperCatalog,
    IChatlistInviteStore chatlistInviteStore,
    IBotAppStore botAppStore,
    IBusinessChatLinkStore businessChatLinkStore,
    IStarGiftCollectionService starGiftCollectionService,
    ILogger<TelegramLinkWebPageResolver> logger,
    Ai.IAiComposeTones? aiTones = null)
    : ITelegramLinkWebPageResolver, ITransientDependency
{
    private const int MaxDescriptionLength = 1024;
    private const int MaxTitleLength = 512;
    private const int MaxSiteNameLength = 128;

    private string JoinChatDomain => serverOptions.CurrentValue.JoinChatDomain;

    private string DefaultSiteName
    {
        get
        {
            var configured = webPageOptions.CurrentValue.SiteName;
            return !string.IsNullOrWhiteSpace(configured) ? Truncate(configured, MaxSiteNameLength)! : "Testgram";
        }
    }

    public bool IsInternalTelegramLink(string normalizedUrl) =>
        TelegramLinkDomainHelper.IsInternalLink(normalizedUrl, JoinChatDomain);

    public (int Offset, string RawUrl)? TryFindConfiguredDomainUrl(string text) =>
        TelegramLinkDomainHelper.TryFindConfiguredHostCandidate(text, JoinChatDomain);

    public async Task<MyTelegram.Schema.IWebPage?> ResolveAsync(
        string normalizedUrl,
        int hash = 0,
        long userId = 0,
        CancellationToken cancellationToken = default)
    {
        if (!TelegramLinkDomainHelper.TryParseInternalLink(normalizedUrl, JoinChatDomain, out var link))
        {
            return null;
        }

        if (link.Segments.Length == 0)
        {
            return null;
        }

        Schema.TWebPage? page;
        try
        {
            page = await DispatchRouteAsync(link, userId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Internal Telegram link preview resolution failed for {Url}", link.CanonicalUrl);
            return null;
        }

        if (page == null)
        {
            return null;
        }

        page.Id = WebPageScraperService.ComputeWebPageId(page.Url);
        page.Hash = ComputeInternalWebPageHash(page);

        if (hash != 0 && page.Hash == hash)
        {
            return new TWebPageNotModified();
        }

        return page;
    }

    private async Task<Schema.TWebPage?> DispatchRouteAsync(
        ParsedTelegramLink link,
        long userId,
        CancellationToken cancellationToken)
    {
        var segments = link.Segments;
        var s0 = segments[0];

        // 1. /+{inviteHash} or /+{phoneNumber}
        if (s0.StartsWith('+'))
        {
            var payload = s0[1..];
            if (string.IsNullOrWhiteSpace(payload))
            {
                return null;
            }

            var invitePage = await ResolveChatInviteAsync(link, payload, cancellationToken);
            if (invitePage != null)
            {
                return invitePage;
            }

            if (IsPhoneCandidate(payload))
            {
                return await ResolvePhoneLinkAsync(link, payload, userId, cancellationToken);
            }

            return null;
        }

        // 2. /joinchat/{hash}
        if (s0.Equals("joinchat", StringComparison.OrdinalIgnoreCase))
        {
            return segments.Length >= 2
                ? await ResolveChatInviteAsync(link, segments[1], cancellationToken)
                : null;
        }

        // 3. /nft/{slug}
        if (s0.Equals("nft", StringComparison.OrdinalIgnoreCase))
        {
            return segments.Length >= 2
                ? await ResolveUniqueStarGiftAsync(link, segments[1], cancellationToken)
                : null;
        }

        // 4. /auction/{slug}
        if (s0.Equals("auction", StringComparison.OrdinalIgnoreCase))
        {
            return segments.Length >= 2
                ? await ResolveStarGiftAuctionAsync(link, segments[1], cancellationToken)
                : null;
        }

        // 5. /addstickers/{shortName} or /addemoji/{shortName}
        if (s0.Equals("addstickers", StringComparison.OrdinalIgnoreCase) ||
            s0.Equals("addemoji", StringComparison.OrdinalIgnoreCase))
        {
            return segments.Length >= 2
                ? await ResolveStickerSetAsync(link, segments[1], cancellationToken)
                : null;
        }

        // 6. /addtheme/{slug}
        if (s0.Equals("addtheme", StringComparison.OrdinalIgnoreCase))
        {
            return segments.Length >= 2
                ? await ResolveThemeAsync(link, segments[1], userId, cancellationToken)
                : null;
        }

        // 7. /bg/{slugOrColors}
        if (s0.Equals("bg", StringComparison.OrdinalIgnoreCase))
        {
            return segments.Length >= 2
                ? await ResolveBackgroundAsync(link, segments[1], userId, cancellationToken)
                : null;
        }

        // 8. /addlist/{slug}
        if (s0.Equals("addlist", StringComparison.OrdinalIgnoreCase))
        {
            return segments.Length >= 2
                ? await ResolveChatlistAsync(link, segments[1], cancellationToken)
                : null;
        }

        // 9. /boost/{username} or /boost?c={channelId}
        if (s0.Equals("boost", StringComparison.OrdinalIgnoreCase))
        {
            if (segments.Length >= 2)
            {
                return await ResolveBoostByUsernameAsync(link, segments[1], userId, cancellationToken);
            }

            if (long.TryParse(link.GetQueryValue("c"), out var boostChannelId) && boostChannelId > 0)
            {
                return await ResolveBoostByChannelIdAsync(link, boostChannelId, userId, cancellationToken);
            }

            return null;
        }

        // 10. /call/{slug}
        if (s0.Equals("call", StringComparison.OrdinalIgnoreCase))
        {
            return segments.Length >= 2
                ? await ResolveConferenceCallAsync(link, segments[1], cancellationToken)
                : null;
        }

        // 11. /giftcode/{slug}
        if (s0.Equals("giftcode", StringComparison.OrdinalIgnoreCase))
        {
            return segments.Length >= 2
                ? await ResolveGiftCodeAsync(link, segments[1], cancellationToken)
                : null;
        }

        // 12. /newbot/{managerBot}[/{suggestedUsername}][?name=...]
        if (s0.Equals("newbot", StringComparison.OrdinalIgnoreCase))
        {
            return segments.Length >= 2
                ? await ResolveNewBotAsync(link, segments[1], segments.Length >= 3 ? segments[2] : null, userId, cancellationToken)
                : null;
        }

        // 13. /contact/{token}
        if (s0.Equals("contact", StringComparison.OrdinalIgnoreCase))
        {
            return segments.Length >= 2
                ? await ResolveContactTokenAsync(link, segments[1], userId, cancellationToken)
                : null;
        }

        // 14. /m/{slug} (Business chat link)
        if (s0.Equals("m", StringComparison.OrdinalIgnoreCase))
        {
            return segments.Length >= 2
                ? await ResolveBusinessChatLinkAsync(link, segments[1], userId, cancellationToken)
                : null;
        }

        // 15. /c/{channelId}/... (private channel message, album, topic message, or boost)
        if (s0.Equals("c", StringComparison.OrdinalIgnoreCase) &&
            segments.Length >= 2 &&
            long.TryParse(segments[1], out var privateChannelId) &&
            privateChannelId > 0)
        {
            if (segments.Length == 2 && link.HasQueryKey("boost"))
            {
                return await ResolveBoostByChannelIdAsync(link, privateChannelId, userId, cancellationToken);
            }

            if (segments.Length == 3 && int.TryParse(segments[2], out var privateMsgId) && privateMsgId > 0)
            {
                return await ResolveChannelMessageByIdAsync(link, privateChannelId, privateMsgId, requireMembership: true, userId, cancellationToken);
            }

            if (segments.Length == 4 &&
                int.TryParse(segments[2], out _) &&
                int.TryParse(segments[3], out var privateTopicMsgId) &&
                privateTopicMsgId > 0)
            {
                return await ResolveChannelMessageByIdAsync(link, privateChannelId, privateTopicMsgId, requireMembership: true, userId, cancellationToken);
            }

            return null;
        }

        // 16. Shared AI compose tone.
        if (s0.Equals("addstyle", StringComparison.OrdinalIgnoreCase))
        {
            if (segments.Length != 2 || aiTones == null || await aiTones.PreviewAsync(segments[1]) is not { } tone)
                return null;
            var preview = CreateBaseWebPage(link, "telegram_aicomposetone", DefaultSiteName, tone.Title, null);
            if (tone.EmojiId is { } icon) preview.Attributes = [new TWebPageAttributeAiComposeTone { EmojiId = icon }];
            return preview;
        }

        // 17. Other reserved non-previewable internal routes (login, confirmphone, proxy, socks, invoice, $slug, etc.)
        if (s0.StartsWith('$') || TelegramLinkDomainHelper.ReservedPathWords.Contains(s0))
        {
            return null;
        }

        // 18. Username-based routes: /{username}[/...]
        return await ResolveUsernameRouteAsync(link, s0, userId, cancellationToken);
    }

    // ------------------------------------------------------------------ Username & peer routes

    private async Task<Schema.TWebPage?> ResolveUsernameRouteAsync(
        ParsedTelegramLink link,
        string rawUsername,
        long userId,
        CancellationToken cancellationToken)
    {
        var normalized = rawUsername.Trim().TrimStart('@').ToLowerInvariant();
        if (string.IsNullOrEmpty(normalized))
        {
            return null;
        }

        var usernameReadModel = await queryProcessor.ProcessAsync(
            new GetUserNameByNameQuery(normalized), cancellationToken);
        if (usernameReadModel == null)
        {
            return null;
        }

        var segments = link.Segments;

        if (usernameReadModel.PeerType == PeerType.User)
        {
            var user = await userAppService.GetAsync((long?)usernameReadModel.PeerId);
            if (user == null || user.IsDeleted == true)
            {
                return null;
            }

            // Disabled collectible usernames are visible only to their owner.
            if (user.UserId != userId && user.Usernames.IsDisabledCollectible(rawUsername))
            {
                return null;
            }

            // /{username}/s/{storyId|live}
            if (segments.Length == 3 && segments[1].Equals("s", StringComparison.OrdinalIgnoreCase))
            {
                return await ResolveStoryAsync(
                    link, user.UserId, StoryHelper.PeerTypeUser, FormatUserName(user), segments[2], userId, cancellationToken);
            }

            // /{username}/a/{albumId}
            if (segments.Length == 3 &&
                segments[1].Equals("a", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(segments[2], out var albumId) &&
                albumId > 0)
            {
                return await ResolveStoryAlbumAsync(
                    link, user.UserId, StoryHelper.PeerTypeUser, FormatUserName(user), albumId, cancellationToken);
            }

            // /{username}/c/{collectionId}
            if (segments.Length == 3 &&
                segments[1].Equals("c", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(segments[2], out var collectionId) &&
                collectionId > 0)
            {
                return await ResolveStarGiftCollectionAsync(
                    link, new StarGiftOwner(user.UserId, 0, user.UserId == userId), collectionId, cancellationToken);
            }

            // /{bot}/{shortName} — direct-link Mini App
            if (segments.Length == 2 && user.Bot)
            {
                return await ResolveDirectBotAppAsync(link, user, segments[1], cancellationToken);
            }

            if (segments.Length != 1)
            {
                return null;
            }

            // Query-string sub-routes on /{username}
            if (int.TryParse(link.GetQueryValue("collection"), out var qCollectionId) && qCollectionId > 0)
            {
                return await ResolveStarGiftCollectionAsync(
                    link, new StarGiftOwner(user.UserId, 0, user.UserId == userId), qCollectionId, cancellationToken);
            }

            if (int.TryParse(link.GetQueryValue("album"), out var qAlbumId) && qAlbumId > 0)
            {
                return await ResolveStoryAlbumAsync(
                    link, user.UserId, StoryHelper.PeerTypeUser, FormatUserName(user), qAlbumId, cancellationToken);
            }

            if (user.Bot && link.HasQueryKey("startapp") && user.BotHasMainApp)
            {
                return await ResolveMainBotAppAsync(link, user, cancellationToken);
            }

            if (user.Bot && (link.HasQueryKey("startgroup") || link.HasQueryKey("startchannel")))
            {
                if (link.HasQueryKey("startgroup") && user.BotNochats)
                {
                    return null;
                }

                return await BuildUserOrBotWebPageAsync(link, user, "telegram_botinvite", userId, descriptionOverride: null);
            }

            return await BuildUserOrBotWebPageAsync(
                link, user, user.Bot ? "telegram_bot" : "telegram_user", userId, descriptionOverride: null);
        }

        if (usernameReadModel.PeerType == PeerType.Channel)
        {
            var channel = await channelAppService.GetAsync((long?)usernameReadModel.PeerId);
            if (channel == null || channel.IsDeleted)
            {
                return null;
            }

            if (channel.CreatorId != userId && channel.Usernames.IsDisabledCollectible(rawUsername))
            {
                return null;
            }

            // /{username}/s/{storyId|live}
            if (segments.Length == 3 && segments[1].Equals("s", StringComparison.OrdinalIgnoreCase))
            {
                return await ResolveStoryAsync(
                    link, channel.ChannelId, StoryHelper.PeerTypeChannel, channel.Title, segments[2], userId, cancellationToken);
            }

            // /{username}/a/{albumId}
            if (segments.Length == 3 &&
                segments[1].Equals("a", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(segments[2], out var albumId) &&
                albumId > 0)
            {
                return await ResolveStoryAlbumAsync(
                    link, channel.ChannelId, StoryHelper.PeerTypeChannel, channel.Title, albumId, cancellationToken);
            }

            // /{username}/c/{collectionId}
            if (segments.Length == 3 &&
                segments[1].Equals("c", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(segments[2], out var collectionId) &&
                collectionId > 0)
            {
                return await ResolveStarGiftCollectionAsync(
                    link, new StarGiftOwner(0, channel.ChannelId, channel.CreatorId == userId), collectionId, cancellationToken);
            }

            // /{username}/{msgId}
            if (segments.Length == 2 && int.TryParse(segments[1], out var msgId) && msgId > 0)
            {
                return await ResolvePublicChannelMessageAsync(link, channel, msgId, userId, cancellationToken);
            }

            // /{username}/{topicId}/{msgId}
            if (segments.Length == 3 &&
                int.TryParse(segments[1], out _) &&
                int.TryParse(segments[2], out var topicMsgId) &&
                topicMsgId > 0)
            {
                return await ResolvePublicChannelMessageAsync(link, channel, topicMsgId, userId, cancellationToken);
            }

            if (segments.Length != 1)
            {
                return null;
            }

            // Query-string sub-routes on /{channelUsername}
            if (int.TryParse(link.GetQueryValue("collection"), out var qCollectionId) && qCollectionId > 0)
            {
                return await ResolveStarGiftCollectionAsync(
                    link, new StarGiftOwner(0, channel.ChannelId, channel.CreatorId == userId), qCollectionId, cancellationToken);
            }

            if (int.TryParse(link.GetQueryValue("album"), out var qAlbumId) && qAlbumId > 0)
            {
                return await ResolveStoryAlbumAsync(
                    link, channel.ChannelId, StoryHelper.PeerTypeChannel, channel.Title, qAlbumId, cancellationToken);
            }

            if (link.HasQueryKey("direct"))
            {
                return await ResolveChannelDirectAsync(link, channel);
            }

            if (link.HasQueryKey("boost"))
            {
                return await BuildBoostWebPageAsync(link, channel);
            }

            if (link.HasQueryKey("livestream") || link.HasQueryKey("videochat") || link.HasQueryKey("voicechat"))
            {
                return await ResolveChannelGroupCallAsync(link, channel, cancellationToken);
            }

            var type = channel.Broadcast ? "telegram_channel" : "telegram_megagroup";
            return await BuildChannelWebPageAsync(link, channel, type);
        }

        return null;
    }

    // ------------------------------------------------------------------ Invites, users, bots, direct, boosts

    private async Task<Schema.TWebPage?> ResolveChatInviteAsync(
        ParsedTelegramLink link,
        string inviteHash,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(inviteHash))
        {
            return null;
        }

        var chatInvite = await queryProcessor.ProcessAsync(new GetChatInviteByLinkQuery(inviteHash), cancellationToken);
        if (chatInvite == null || chatInvite.Revoked)
        {
            return null;
        }

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (chatInvite.ExpireDate is > 0 && chatInvite.ExpireDate.Value < now)
        {
            return null;
        }

        var channel = await channelAppService.GetAsync((long?)chatInvite.PeerId);
        if (channel == null || channel.IsDeleted)
        {
            return null;
        }

        var type = (channel.Broadcast, chatInvite.RequestNeeded) switch
        {
            (true, true) => "telegram_channel_request",
            (true, false) => "telegram_channel",
            (false, true) => "telegram_megagroup_request",
            (false, false) => "telegram_megagroup"
        };

        return await BuildChannelWebPageAsync(link, channel, type);
    }

    private async Task<Schema.TWebPage?> ResolveChannelDirectAsync(ParsedTelegramLink link, IChannelReadModel channel)
    {
        if (!channel.IsMonoforum && !channel.BroadcastMessagesAllowed && !channel.LinkedMonoforumId.HasValue)
        {
            return null;
        }

        var photo = await LoadPhotoAsync(channel.PhotoId);
        var description = !string.IsNullOrWhiteSpace(channel.About)
            ? channel.About
            : "Send a direct message to this channel.";

        return CreateBaseWebPage(
            link,
            type: "telegram_channel_direct",
            siteName: DefaultSiteName,
            title: channel.Title,
            description: description,
            photo: photo);
    }

    private async Task<Schema.TWebPage?> ResolvePhoneLinkAsync(
        ParsedTelegramLink link,
        string rawPhone,
        long userId,
        CancellationToken cancellationToken)
    {
        var phone = ContactPhoneHelper.NormalizePhone(rawPhone);
        if (string.IsNullOrEmpty(phone))
        {
            return null;
        }

        var user = await queryProcessor.ProcessAsync(new GetUserByPhoneNumberQuery(phone), cancellationToken);
        if (user == null || user.IsDeleted == true || user.Bot || PeerKindHelper.IsSystemUserId(user.UserId))
        {
            return null;
        }

        if (userId > 0 && user.UserId != userId)
        {
            var denied = false;
            await privacyAppService.ApplyPrivacyAsync(userId, user.UserId, _ => denied = true, [PrivacyType.AddedByPhone]);
            if (denied)
            {
                return null;
            }
        }
        else if (userId <= 0)
        {
            return null;
        }

        return await BuildUserOrBotWebPageAsync(link, user, "telegram_user", userId, descriptionOverride: null);
    }

    private async Task<Schema.TWebPage?> ResolveContactTokenAsync(
        ParsedTelegramLink link,
        string token,
        long userId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 256)
        {
            return null;
        }

        var doc = await mongoDatabase.GetCollection<BsonDocument>("contact_tokens")
            .Find(Builders<BsonDocument>.Filter.Eq("_id", token))
            .FirstOrDefaultAsync(cancellationToken);
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (doc == null || ReadInt32(doc, "Expires") < now)
        {
            return null;
        }

        var targetUserId = ReadInt64(doc, "UserId");
        var user = await userAppService.GetAsync((long?)targetUserId);
        if (user == null || user.IsDeleted == true)
        {
            return null;
        }

        return await BuildUserOrBotWebPageAsync(link, user, "telegram_user", userId, descriptionOverride: null);
    }

    private async Task<Schema.TWebPage?> ResolveBusinessChatLinkAsync(
        ParsedTelegramLink link,
        string slug,
        long userId,
        CancellationToken cancellationToken)
    {
        var parsedSlug = businessChatLinkStore.ParseSlug(slug);
        if (string.IsNullOrEmpty(parsedSlug))
        {
            return null;
        }

        // Read-only lookup: link preview generation must not inflate business link click counts.
        var chatLink = await businessChatLinkStore.GetAsync(parsedSlug);
        if (chatLink == null)
        {
            return null;
        }

        var user = await userAppService.GetAsync((long?)chatLink.UserId);
        if (user == null || user.IsDeleted == true)
        {
            return null;
        }

        var desc = !string.IsNullOrWhiteSpace(chatLink.Message) ? chatLink.Message : null;
        return await BuildUserOrBotWebPageAsync(link, user, "telegram_user", userId, descriptionOverride: desc);
    }

    private async Task<Schema.TWebPage?> ResolveDirectBotAppAsync(
        ParsedTelegramLink link,
        IUserReadModel bot,
        string shortName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(shortName))
        {
            return null;
        }

        var lookup = await botAppStore.ResolveAsync(
            new TInputBotAppShortName
            {
                BotId = new TInputUser { UserId = bot.UserId, AccessHash = 0 },
                ShortName = shortName
            },
            inputUser => inputUser is TInputUser u ? u.UserId : null);

        if (lookup == null)
        {
            return null;
        }

        if (botAppStore.ToBotApp(lookup.Value.Document) is not MyTelegram.Schema.TBotApp app)
        {
            return null;
        }

        var photo = app.Photo is TPhoto appPhoto ? appPhoto : await LoadPhotoAsync(bot.ProfilePhotoId);
        var document = app.Document is TDocument appDoc ? appDoc : null;
        var botName = FormatUserName(bot);

        var page = CreateBaseWebPage(
            link,
            type: "telegram_botapp",
            siteName: !string.IsNullOrWhiteSpace(botName) ? botName : DefaultSiteName,
            title: !string.IsNullOrWhiteSpace(app.Title) ? app.Title : botName,
            description: !string.IsNullOrWhiteSpace(app.Description) ? app.Description : bot.About,
            photo: photo,
            document: document);
        page.HasLargeMedia = photo != null;
        return page;
    }

    private async Task<Schema.TWebPage?> ResolveMainBotAppAsync(
        ParsedTelegramLink link,
        IUserReadModel bot,
        CancellationToken cancellationToken)
    {
        var botName = FormatUserName(bot);
        var photo = await LoadPhotoAsync(bot.ProfilePhotoId);
        var description = !string.IsNullOrWhiteSpace(bot.About)
            ? bot.About
            : !string.IsNullOrWhiteSpace(bot.UserName) ? $"@{bot.UserName}" : null;

        return CreateBaseWebPage(
            link,
            type: "telegram_botapp",
            siteName: DefaultSiteName,
            title: botName,
            description: description,
            photo: photo);
    }

    private async Task<Schema.TWebPage?> ResolveNewBotAsync(
        ParsedTelegramLink link,
        string managerUsername,
        string? suggestedUsername,
        long userId,
        CancellationToken cancellationToken)
    {
        var normalized = managerUsername.Trim().TrimStart('@').ToLowerInvariant();
        if (string.IsNullOrEmpty(normalized))
        {
            return null;
        }

        var usernameModel = await queryProcessor.ProcessAsync(new GetUserNameByNameQuery(normalized), cancellationToken);
        if (usernameModel is not { PeerType: PeerType.User })
        {
            return null;
        }

        var managerBot = await userAppService.GetAsync((long?)usernameModel.PeerId);
        if (managerBot == null || !managerBot.Bot || managerBot.IsDeleted == true)
        {
            return null;
        }

        var photo = await LoadPhotoAsync(managerBot.ProfilePhotoId);
        var suggestedName = link.GetQueryValue("name");
        var title = !string.IsNullOrWhiteSpace(suggestedName)
            ? suggestedName
            : !string.IsNullOrWhiteSpace(suggestedUsername)
                ? $"@{suggestedUsername.TrimStart('@')}"
                : "Create a New Bot";
        var description = $"Managed by @{managerBot.UserName ?? normalized}";

        return CreateBaseWebPage(
            link,
            type: "telegram_newbot",
            siteName: DefaultSiteName,
            title: title,
            description: description,
            photo: photo);
    }

    // ------------------------------------------------------------------ Messages & Albums

    private async Task<Schema.TWebPage?> ResolvePublicChannelMessageAsync(
        ParsedTelegramLink link,
        IChannelReadModel channel,
        int messageId,
        long userId,
        CancellationToken cancellationToken)
    {
        // Handle ?comment={commentId} pointing to the linked discussion group.
        if (int.TryParse(link.GetQueryValue("comment"), out var commentId) &&
            commentId > 0 &&
            channel.LinkedChatId is > 0)
        {
            var linkedChannel = await channelAppService.GetAsync((long?)channel.LinkedChatId.Value);
            if (linkedChannel != null && !linkedChannel.IsDeleted)
            {
                return await BuildChannelMessageWebPageAsync(link, linkedChannel, commentId, requireMembership: false, userId, cancellationToken);
            }
        }

        return await BuildChannelMessageWebPageAsync(link, channel, messageId, requireMembership: false, userId, cancellationToken);
    }

    private async Task<Schema.TWebPage?> ResolveChannelMessageByIdAsync(
        ParsedTelegramLink link,
        long channelId,
        int messageId,
        bool requireMembership,
        long userId,
        CancellationToken cancellationToken)
    {
        var channel = await channelAppService.GetAsync((long?)channelId);
        if (channel == null || channel.IsDeleted)
        {
            return null;
        }

        return await BuildChannelMessageWebPageAsync(link, channel, messageId, requireMembership, userId, cancellationToken);
    }

    private async Task<Schema.TWebPage?> BuildChannelMessageWebPageAsync(
        ParsedTelegramLink link,
        IChannelReadModel channel,
        int messageId,
        bool requireMembership,
        long userId,
        CancellationToken cancellationToken)
    {
        if (requireMembership)
        {
            if (userId <= 0 || !await channelAppService.IsChannelMemberAsync(userId, channel.ChannelId))
            {
                return null;
            }
        }

        if (channel.NoForwards)
        {
            return null;
        }

        var message = await queryProcessor.ProcessAsync(
            new GetMessageByPeerIdAndMessageIdQuery(channel.ChannelId, messageId),
            cancellationToken);
        if (message == null ||
            message.NoForwards ||
            message.SendMessageType == SendMessageType.MessageService)
        {
            return null;
        }

        // Grouped media album (unless ?single is requested).
        if (message.GroupedId is > 0 && !link.HasQueryKey("single"))
        {
            var albumPage = await TryBuildAlbumWebPageAsync(link, channel, message, cancellationToken);
            if (albumPage != null)
            {
                return albumPage;
            }
        }

        var text = DecryptMessageText(message);
        var media = ExtractMessageMedia(message);
        var photo = media is TMessageMediaPhoto { Photo: TPhoto p } ? p : null;
        var document = media is TMessageMediaDocument { Document: TDocument d } ? d : null;
        var videoCoverPhoto = media is TMessageMediaDocument { VideoCover: TPhoto cover } ? cover : null;
        if (photo == null && videoCoverPhoto != null)
        {
            photo = videoCoverPhoto;
        }

        var author = await ResolveMessageAuthorAsync(channel, message);
        var description = !string.IsNullOrWhiteSpace(text) ? text : null;

        var webPage = CreateBaseWebPage(
            link,
            type: "telegram_message",
            siteName: !string.IsNullOrWhiteSpace(channel.Title) ? channel.Title : DefaultSiteName,
            title: !string.IsNullOrWhiteSpace(channel.Title) ? channel.Title : author,
            description: description,
            photo: photo,
            document: document,
            author: author);

        if (videoCoverPhoto != null && document != null)
        {
            webPage.VideoCoverPhoto = true;
        }

        webPage.HasLargeMedia = photo != null;
        return webPage;
    }

    private async Task<Schema.TWebPage?> TryBuildAlbumWebPageAsync(
        ParsedTelegramLink link,
        IChannelReadModel channel,
        IMessageReadModel anchorMessage,
        CancellationToken cancellationToken)
    {
        var grouped = await queryProcessor.ProcessAsync(
            new GetMessagesByGroupedIdQuery(channel.ChannelId, anchorMessage.GroupedId!.Value),
            cancellationToken);

        var ordered = grouped
            .Where(m => !m.NoForwards && m.SendMessageType != SendMessageType.MessageService)
            .OrderBy(m => m.MessageId)
            .ToList();

        if (ordered.Count < 2)
        {
            return null;
        }

        var collageItems = new TVector<IPageBlock>();
        var photos = new TVector<IPhoto>();
        var documents = new TVector<IDocument>();
        TPhoto? firstPhoto = null;
        TDocument? firstVideo = null;
        string? albumCaption = null;

        foreach (var item in ordered)
        {
            if (string.IsNullOrEmpty(albumCaption))
            {
                var candidateCaption = DecryptMessageText(item);
                if (!string.IsNullOrWhiteSpace(candidateCaption))
                {
                    albumCaption = candidateCaption;
                }
            }

            var itemMedia = ExtractMessageMedia(item);
            if (itemMedia is TMessageMediaPhoto { Photo: TPhoto itemPhoto })
            {
                photos.Add(itemPhoto);
                firstPhoto ??= itemPhoto;
                collageItems.Add(new TPageBlockPhoto
                {
                    PhotoId = itemPhoto.Id,
                    Caption = new TPageCaption
                    {
                        Text = new TTextEmpty(),
                        Credit = new TTextEmpty()
                    }
                });
            }
            else if (itemMedia is TMessageMediaDocument { Document: TDocument itemDoc } &&
                     IsAlbumVideoOrAnimation(itemDoc))
            {
                documents.Add(itemDoc);
                firstVideo ??= itemDoc;
                collageItems.Add(new TPageBlockVideo
                {
                    VideoId = itemDoc.Id,
                    Autoplay = IsAnimationDocument(itemDoc),
                    Loop = IsAnimationDocument(itemDoc),
                    Caption = new TPageCaption
                    {
                        Text = new TTextEmpty(),
                        Credit = new TTextEmpty()
                    }
                });
            }
        }

        // tdesktop ExtractCollage strictly requires >= 2 photo/video items in pageBlockCollage.
        if (collageItems.Count < 2)
        {
            return null;
        }

        var cachedPage = new TPage
        {
            V2 = true,
            Part = false,
            Url = link.CanonicalUrl,
            Blocks =
            [
                new TPageBlockCollage
                {
                    Items = collageItems,
                    Caption = new TPageCaption
                    {
                        Text = new TTextEmpty(),
                        Credit = new TTextEmpty()
                    }
                }
            ],
            Photos = photos,
            Documents = documents
        };

        var author = await ResolveMessageAuthorAsync(channel, anchorMessage);

        // Android ChatMessageCell checks (webpage.photo instanceof TL_photo || isVideoDocument(webpage.document))
        // alongside webpage.cached_page to render telegram_album collages.
        return new Schema.TWebPage
        {
            Url = link.CanonicalUrl,
            DisplayUrl = link.DisplayUrl,
            Type = "telegram_album",
            SiteName = !string.IsNullOrWhiteSpace(channel.Title) ? Truncate(channel.Title, MaxSiteNameLength) : DefaultSiteName,
            Title = Truncate(channel.Title, MaxTitleLength),
            Description = Truncate(albumCaption, MaxDescriptionLength),
            Author = Truncate(author, MaxSiteNameLength),
            Photo = firstPhoto,
            Document = firstPhoto == null ? firstVideo : null,
            CachedPage = cachedPage
        };
    }

    // ------------------------------------------------------------------ Star Gifts: NFT, Collections, Auctions

    private async Task<Schema.TWebPage?> ResolveUniqueStarGiftAsync(
        ParsedTelegramLink link,
        string slug,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return null;
        }

        var doc = await mongoDatabase.GetCollection<UniqueStarGiftDocument>("unique-star-gifts")
            .Find(d => d.Slug == slug)
            .FirstOrDefaultAsync(cancellationToken);
        if (doc == null)
        {
            return null;
        }

        var themeAvailable = doc.ThemeAvailable;
        if (!themeAvailable && doc.GiftId > 0)
        {
            var giftType = await mongoDatabase.GetCollection<StarGiftDocument>("star-gifts")
                .Find(g => g.GiftId == doc.GiftId)
                .FirstOrDefaultAsync(cancellationToken);
            if (giftType?.ThemeAvailable == true)
            {
                themeAvailable = true;
            }
        }

        var uniqueGift = UniqueStarGiftHelper.ToTl(doc, themeAvailableOverride: themeAvailable);
        var title = $"{doc.Title} #{doc.Num}";
        var traitParts = new List<string>(3);
        var model = doc.Attributes.FirstOrDefault(a => a.Type == "model")?.Name;
        var backdrop = doc.Attributes.FirstOrDefault(a => a.Type == "backdrop")?.Name;
        var pattern = doc.Attributes.FirstOrDefault(a => a.Type == "pattern")?.Name;
        if (!string.IsNullOrWhiteSpace(model)) traitParts.Add($"Model: {model}");
        if (!string.IsNullOrWhiteSpace(backdrop)) traitParts.Add($"Backdrop: {backdrop}");
        if (!string.IsNullOrWhiteSpace(pattern)) traitParts.Add($"Symbol: {pattern}");
        var description = traitParts.Count > 0 ? string.Join(" · ", traitParts) : "Collectible Gift";

        var page = CreateBaseWebPage(
            link,
            type: "telegram_nft",
            siteName: DefaultSiteName,
            title: title,
            description: description);
        page.Attributes = [new TWebPageAttributeUniqueStarGift { Gift = uniqueGift }];
        return page;
    }

    private async Task<Schema.TWebPage?> ResolveStarGiftCollectionAsync(
        ParsedTelegramLink link,
        StarGiftOwner owner,
        int collectionId,
        CancellationToken cancellationToken)
    {
        var preview = await starGiftCollectionService.GetPreviewAsync(owner, collectionId, maxIcons: 4, cancellationToken);
        if (preview == null)
        {
            return null;
        }

        var (collection, icons) = preview.Value;
        var count = collection.Items.Count;
        var description = count == 1 ? "1 gift" : $"{count} gifts";

        var page = CreateBaseWebPage(
            link,
            type: "telegram_collection",
            siteName: DefaultSiteName,
            title: collection.Title,
            description: description);
        page.Attributes =
        [
            new TWebPageAttributeStarGiftCollection
            {
                Icons = new TVector<IDocument>(icons)
            }
        ];
        return page;
    }

    private async Task<Schema.TWebPage?> ResolveStarGiftAuctionAsync(
        ParsedTelegramLink link,
        string slug,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return null;
        }

        var auction = await AuctionHelper.FindAsync(mongoDatabase, new TInputStarGiftAuctionSlug { Slug = slug });
        if (auction == null)
        {
            return null;
        }

        var giftDoc = await mongoDatabase.GetCollection<StarGiftDocument>("star-gifts")
            .Find(g => g.GiftId == auction.GiftId)
            .FirstOrDefaultAsync(cancellationToken);
        if (giftDoc == null)
        {
            return null;
        }

        giftDoc.AvailabilityRemains = Math.Max(0, auction.GiftsLeft);
        var tlGift = StarGiftTlBuilder.FromGift(giftDoc);
        var title = !string.IsNullOrWhiteSpace(giftDoc.Title) ? giftDoc.Title : "Gift Auction";
        var description = auction.Finished
            ? "Gift auction finished"
            : $"{Math.Max(0, auction.GiftsLeft)} gifts left in auction";

        var page = CreateBaseWebPage(
            link,
            type: "telegram_auction",
            siteName: DefaultSiteName,
            title: title,
            description: description);
        page.Attributes =
        [
            new TWebPageAttributeStarGiftAuction
            {
                Gift = tlGift,
                EndDate = auction.EndDate
            }
        ];
        return page;
    }

    // ------------------------------------------------------------------ Stickers, Stories, Story Albums

    private async Task<Schema.TWebPage?> ResolveStickerSetAsync(
        ParsedTelegramLink link,
        string shortName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(shortName))
        {
            return null;
        }

        var setDoc = await stickerSetStore.FindByShortNameAsync(shortName, cancellationToken);
        if (setDoc == null)
        {
            return null;
        }

        var previewDocs = await stickerSetMapper.BuildPreviewDocumentsAsync(setDoc, maxCount: 4, cancellationToken);
        if (previewDocs.Count == 0)
        {
            return null;
        }

        var title = setDoc.GetString("Title");
        var isEmoji = setDoc.GetBool("Emojis");
        var isTextColor = setDoc.GetBool("TextColor");
        var totalCount = setDoc.GetInt32("Count", setDoc.GetInt64List("DocumentIds").Count);
        var unit = isEmoji
            ? (totalCount == 1 ? "custom emoji" : "custom emojis")
            : (totalCount == 1 ? "sticker" : "stickers");

        var page = CreateBaseWebPage(
            link,
            type: "telegram_stickerset",
            siteName: DefaultSiteName,
            title: !string.IsNullOrWhiteSpace(title) ? title : shortName,
            description: $"{totalCount} {unit}");
        page.Attributes =
        [
            new TWebPageAttributeStickerSet
            {
                Emojis = isEmoji,
                TextColor = isTextColor,
                Stickers = new TVector<IDocument>(previewDocs)
            }
        ];
        return page;
    }

    private async Task<Schema.TWebPage?> ResolveStoryAsync(
        ParsedTelegramLink link,
        long ownerPeerId,
        int ownerPeerType,
        string ownerDisplayName,
        string storySegment,
        long userId,
        CancellationToken cancellationToken)
    {
        // Enforce private channel read access before reading stories.
        if (ownerPeerType == StoryHelper.PeerTypeChannel)
        {
            var channel = await channelAppService.GetAsync((long?)ownerPeerId);
            if (channel == null || channel.IsDeleted)
            {
                return null;
            }

            if (string.IsNullOrEmpty(channel.UserName) &&
                (userId <= 0 || !await channelAppService.IsChannelMemberAsync(userId, channel.ChannelId)))
            {
                return null;
            }
        }

        var storiesCol = mongoDatabase.GetCollection<StoryDocument>("stories");
        StoryDocument? story;
        if (storySegment.Equals("live", StringComparison.OrdinalIgnoreCase))
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            story = await storiesCol
                .Find(Builders<StoryDocument>.Filter.And(
                    Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerId, ownerPeerId),
                    Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerType, ownerPeerType),
                    Builders<StoryDocument>.Filter.Eq(s => s.IsLive, true),
                    Builders<StoryDocument>.Filter.Eq(s => s.Deleted, false),
                    Builders<StoryDocument>.Filter.Gt(s => s.ExpireDate, now)))
                .SortByDescending(s => s.StoryId)
                .FirstOrDefaultAsync(cancellationToken);
        }
        else if (int.TryParse(storySegment, out var storyId) && storyId > 0)
        {
            story = await storiesCol
                .Find(Builders<StoryDocument>.Filter.And(
                    Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerId, ownerPeerId),
                    Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerType, ownerPeerType),
                    Builders<StoryDocument>.Filter.Eq(s => s.StoryId, storyId),
                    Builders<StoryDocument>.Filter.Eq(s => s.Deleted, false)))
                .FirstOrDefaultAsync(cancellationToken);
        }
        else
        {
            return null;
        }

        if (story == null)
        {
            return null;
        }

        var viewerContext = await storyAccessService.GetViewerContextAsync(userId, [ownerPeerId]);
        if (!StoryHelper.CanViewStory(story, userId, viewerContext))
        {
            return null;
        }

        var isOwner = userId > 0 && await storyAccessService.CanActAsPeerAsync(ownerPeerId, ownerPeerType, userId, StoryRight.Edit);
        var photos = await storyResponseBuilder.GetStoryPhotosAsync([story]);
        var documents = await storyResponseBuilder.GetStoryDocumentsAsync([story]);
        photos.TryGetValue(story.MediaFileId, out var storyPhoto);
        documents.TryGetValue(story.MediaFileId, out var storyDocument);

        // Android hides telegram_story previews if webPageAttributeStory.story is null;
        // always embed the resolved StoryItem here.
        var storyItem = StoryHelper.ConvertToStoryItem(
            fileReferenceHelper, story, userId, null, isOwner,
            photo: storyPhoto, document: storyDocument);
        if (storyItem is TStoryItemDeleted)
        {
            return null;
        }

        IPhoto? webPagePhoto = null;
        IDocument? webPageDocument = null;
        if (storyItem is TStoryItem fullStory)
        {
            if (fullStory.Media is TMessageMediaPhoto { Photo: TPhoto p })
            {
                webPagePhoto = p;
            }
            else if (fullStory.Media is TMessageMediaDocument { Document: TDocument d })
            {
                webPageDocument = d;
            }
        }

        IPeer tlPeer = ownerPeerType == StoryHelper.PeerTypeChannel
            ? new TPeerChannel { ChannelId = ownerPeerId }
            : new TPeerUser { UserId = ownerPeerId };

        var page = CreateBaseWebPage(
            link,
            type: story.IsLive ? "telegram_story_live" : "telegram_story",
            siteName: DefaultSiteName,
            title: !string.IsNullOrWhiteSpace(ownerDisplayName) ? ownerDisplayName : "Story",
            description: story.Caption,
            photo: webPagePhoto,
            document: webPageDocument);
        page.Attributes =
        [
            new TWebPageAttributeStory
            {
                Peer = tlPeer,
                Id = story.StoryId,
                Story = storyItem
            }
        ];
        return page;
    }

    private async Task<Schema.TWebPage?> ResolveStoryAlbumAsync(
        ParsedTelegramLink link,
        long ownerPeerId,
        int ownerPeerType,
        string ownerDisplayName,
        int albumId,
        CancellationToken cancellationToken)
    {
        var albumDoc = await storyAlbumService.GetAlbumAsync(ownerPeerId, ownerPeerType, albumId);
        if (albumDoc == null)
        {
            return null;
        }

        var tlAlbum = await storyAlbumService.ToStoryAlbumAsync(albumDoc) as TStoryAlbum;
        var title = !string.IsNullOrWhiteSpace(albumDoc.Title) ? albumDoc.Title : "Story Album";
        var photo = tlAlbum?.IconPhoto is TPhoto iconPhoto ? iconPhoto : null;
        var document = tlAlbum?.IconVideo is TDocument iconVideo ? iconVideo : null;

        return CreateBaseWebPage(
            link,
            type: "telegram_story_album",
            siteName: DefaultSiteName,
            title: title,
            description: !string.IsNullOrWhiteSpace(ownerDisplayName) ? ownerDisplayName : null,
            photo: photo,
            document: document);
    }

    // ------------------------------------------------------------------ Themes, Wallpapers, Folders

    private async Task<Schema.TWebPage?> ResolveThemeAsync(
        ParsedTelegramLink link,
        string slug,
        long userId,
        CancellationToken cancellationToken)
    {
        var theme = await cloudThemeService.GetThemeForWebPageAsync(slug, userId, cancellationToken);
        if (theme == null)
        {
            return null;
        }

        if (theme.Documents.Count == 0 && theme.Settings == null)
        {
            return null;
        }

        var page = CreateBaseWebPage(
            link,
            type: "telegram_theme",
            siteName: DefaultSiteName,
            title: theme.Title,
            description: "Color Theme");
        page.Attributes =
        [
            new TWebPageAttributeTheme
            {
                Documents = theme.Documents.Count > 0 ? new TVector<IDocument>(theme.Documents) : null,
                Settings = theme.Settings
            }
        ];
        return page;
    }

    private async Task<Schema.TWebPage?> ResolveBackgroundAsync(
        ParsedTelegramLink link,
        string slugOrColor,
        long userId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(slugOrColor))
        {
            return null;
        }

        // Case A: solid color or 2..4-color gradient encoded directly in path (no document needed).
        if (IsValidHexColorWallpaperSpec(slugOrColor))
        {
            return CreateBaseWebPage(
                link,
                type: "telegram_background",
                siteName: DefaultSiteName,
                title: "Chat Background",
                description: string.Empty);
        }

        // Case B: image or pattern wallpaper looked up in catalog by slug.
        var row = await wallPaperCatalog.FindBySlugAsync(slugOrColor);
        if (row == null)
        {
            return null;
        }

        var built = await wallPaperCatalog.BuildAsync(row, userId);
        if (built == null)
        {
            return null;
        }

        IDocument? doc = built is TWallPaper wp ? wp.Document : null;
        return CreateBaseWebPage(
            link,
            type: "telegram_background",
            siteName: DefaultSiteName,
            title: "Chat Background",
            description: string.Empty,
            photo: null,
            document: doc);
    }

    private async Task<Schema.TWebPage?> ResolveChatlistAsync(
        ParsedTelegramLink link,
        string slug,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return null;
        }

        var invite = await chatlistInviteStore.GetBySlugAsync(slug, cancellationToken);
        if (invite == null || invite.Revoked)
        {
            return null;
        }

        var count = invite.PeerIds.Count;
        var description = count == 1 ? "1 chat" : $"{count} chats";
        return CreateBaseWebPage(
            link,
            type: "telegram_chatlist",
            siteName: DefaultSiteName,
            title: !string.IsNullOrWhiteSpace(invite.Title) ? invite.Title : "Folder",
            description: description);
    }

    // ------------------------------------------------------------------ Boosts, Calls, Giftcodes

    private async Task<Schema.TWebPage?> ResolveBoostByUsernameAsync(
        ParsedTelegramLink link,
        string rawUsername,
        long userId,
        CancellationToken cancellationToken)
    {
        var normalized = rawUsername.Trim().TrimStart('@').ToLowerInvariant();
        var usernameModel = await queryProcessor.ProcessAsync(new GetUserNameByNameQuery(normalized), cancellationToken);
        if (usernameModel is not { PeerType: PeerType.Channel })
        {
            return null;
        }

        var channel = await channelAppService.GetAsync((long?)usernameModel.PeerId);
        if (channel == null || channel.IsDeleted || channel.IsMonoforum)
        {
            return null;
        }

        if (channel.CreatorId != userId && channel.Usernames.IsDisabledCollectible(rawUsername))
        {
            return null;
        }

        return await BuildBoostWebPageAsync(link, channel);
    }

    private async Task<Schema.TWebPage?> ResolveBoostByChannelIdAsync(
        ParsedTelegramLink link,
        long channelId,
        long userId,
        CancellationToken cancellationToken)
    {
        var channel = await channelAppService.GetAsync((long?)channelId);
        if (channel == null || channel.IsDeleted || channel.IsMonoforum)
        {
            return null;
        }

        var hasPublicUsername = !string.IsNullOrEmpty(channel.UserName) ||
                                channel.Usernames?.Any(u => u.Active) == true;
        if (!hasPublicUsername && (userId <= 0 || !await channelAppService.IsChannelMemberAsync(userId, channel.ChannelId)))
        {
            return null;
        }

        return await BuildBoostWebPageAsync(link, channel);
    }

    private async Task<Schema.TWebPage> BuildBoostWebPageAsync(ParsedTelegramLink link, IChannelReadModel channel)
    {
        var photo = await LoadPhotoAsync(channel.PhotoId);
        var type = channel.Broadcast ? "telegram_channel_boost" : "telegram_group_boost";
        var description = !string.IsNullOrWhiteSpace(channel.About)
            ? channel.About
            : channel.Broadcast ? "Boost this channel" : "Boost this group";

        return CreateBaseWebPage(
            link,
            type: type,
            siteName: DefaultSiteName,
            title: channel.Title,
            description: description,
            photo: photo);
    }

    private async Task<Schema.TWebPage?> ResolveConferenceCallAsync(
        ParsedTelegramLink link,
        string slug,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return null;
        }

        var groupCalls = mongoDatabase.GetCollection<GroupCallDocument>("group_calls");
        var filter = Builders<GroupCallDocument>.Filter.And(
            Builders<GroupCallDocument>.Filter.Eq(g => g.Conference, true),
            Builders<GroupCallDocument>.Filter.Eq(g => g.Active, true),
            Builders<GroupCallDocument>.Filter.Or(
                Builders<GroupCallDocument>.Filter.Eq(g => g.InviteHash, slug),
                Builders<GroupCallDocument>.Filter.Regex(g => g.InviteLink, new BsonRegularExpression($"/call/{Regex.Escape(slug)}$", "i"))));

        var call = await groupCalls.Find(filter).FirstOrDefaultAsync(cancellationToken);
        if (call == null)
        {
            return null;
        }

        var activeParticipants = call.Participants.Count(p => !p.Left);
        var description = activeParticipants > 0
            ? (activeParticipants == 1 ? "1 participant" : $"{activeParticipants} participants")
            : "Join this group call";

        return CreateBaseWebPage(
            link,
            type: "telegram_call",
            siteName: DefaultSiteName,
            title: !string.IsNullOrWhiteSpace(call.Title) ? call.Title : "Group Call",
            description: description);
    }

    private async Task<Schema.TWebPage?> ResolveChannelGroupCallAsync(
        ParsedTelegramLink link,
        IChannelReadModel channel,
        CancellationToken cancellationToken)
    {
        var isLivestreamQuery = link.HasQueryKey("livestream");
        var isVideoChatQuery = link.HasQueryKey("videochat");
        var inviteHash = link.GetQueryValue("livestream")
                         ?? link.GetQueryValue("videochat")
                         ?? link.GetQueryValue("voicechat");

        var groupCalls = mongoDatabase.GetCollection<GroupCallDocument>("group_calls");
        var call = await groupCalls
            .Find(Builders<GroupCallDocument>.Filter.And(
                Builders<GroupCallDocument>.Filter.Eq(g => g.PeerId, channel.ChannelId),
                Builders<GroupCallDocument>.Filter.Eq(g => g.Active, true)))
            .SortByDescending(g => g.Date)
            .FirstOrDefaultAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(inviteHash) &&
            (call == null || !string.Equals(call.InviteHash, inviteHash, StringComparison.Ordinal)))
        {
            return null;
        }

        var photo = await LoadPhotoAsync(channel.PhotoId);
        var type = (channel.Broadcast || isLivestreamQuery)
            ? "telegram_livestream"
            : isVideoChatQuery
                ? "telegram_videochat"
                : "telegram_voicechat";

        var title = !string.IsNullOrWhiteSpace(call?.Title) ? call!.Title! : channel.Title;
        var description = !string.IsNullOrWhiteSpace(channel.About)
            ? channel.About
            : type == "telegram_livestream" ? "Join live stream" : "Join voice chat";

        return CreateBaseWebPage(
            link,
            type: type,
            siteName: DefaultSiteName,
            title: title,
            description: description,
            photo: photo);
    }

    private async Task<Schema.TWebPage?> ResolveGiftCodeAsync(
        ParsedTelegramLink link,
        string slug,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return null;
        }

        var code = await mongoDatabase.GetCollection<BsonDocument>(GiveawayDocumentReader.GiftCodesCollectionName)
            .Find(Builders<BsonDocument>.Filter.Eq("Slug", slug))
            .FirstOrDefaultAsync(cancellationToken);
        if (code == null)
        {
            return null;
        }

        var days = GiveawayDocumentReader.ResolveGiftCodeDays(code);
        var months = days >= 28 ? Math.Max(1, (int)Math.Round(days / 30.0)) : 0;
        var durationLabel = months > 0
            ? (months == 1 ? "1 month" : $"{months} months")
            : (days == 1 ? "1 day" : $"{days} days");

        return CreateBaseWebPage(
            link,
            type: "telegram_giftcode",
            siteName: DefaultSiteName,
            title: $"{DefaultSiteName} Premium",
            description: $"Gift link for {durationLabel} of Premium");
    }

    // ------------------------------------------------------------------ Shared builders & helpers

    private async Task<Schema.TWebPage> BuildChannelWebPageAsync(
        ParsedTelegramLink link,
        IChannelReadModel channel,
        string type)
    {
        var photo = await LoadPhotoAsync(channel.PhotoId);
        var description = !string.IsNullOrWhiteSpace(channel.About)
            ? channel.About
            : FormatParticipantsCount(channel.ParticipantsCount, channel.Broadcast);

        return CreateBaseWebPage(
            link,
            type: type,
            siteName: DefaultSiteName,
            title: channel.Title,
            description: description,
            photo: photo);
    }

    private async Task<Schema.TWebPage> BuildUserOrBotWebPageAsync(
        ParsedTelegramLink link,
        IUserReadModel user,
        string type,
        long requestingUserId,
        string? descriptionOverride)
    {
        var photo = await LoadUserPhotoWithPrivacyAsync(user, requestingUserId);
        var fullName = FormatUserName(user);
        var description = !string.IsNullOrWhiteSpace(descriptionOverride)
            ? descriptionOverride
            : !string.IsNullOrWhiteSpace(user.About)
                ? user.About
                : !string.IsNullOrWhiteSpace(user.UserName) ? $"@{user.UserName}" : null;

        return CreateBaseWebPage(
            link,
            type: type,
            siteName: DefaultSiteName,
            title: fullName,
            description: description,
            photo: photo);
    }

    private async Task<IPhoto?> LoadUserPhotoWithPrivacyAsync(IUserReadModel user, long requestingUserId)
    {
        if (!user.ProfilePhotoId.HasValue)
        {
            return null;
        }

        var photoId = user.ProfilePhotoId.Value;
        if (!user.Bot && requestingUserId != user.UserId)
        {
            var hidden = false;
            if (requestingUserId > 0)
            {
                await privacyAppService.ApplyPrivacyAsync(
                    requestingUserId,
                    user.UserId,
                    _ => hidden = true,
                    [PrivacyType.ProfilePhoto]);
            }
            else
            {
                hidden = true;
            }

            if (hidden)
            {
                photoId = user.FallbackPhotoId ?? 0;
                if (photoId <= 0)
                {
                    return null;
                }
            }
        }

        return await LoadPhotoAsync(photoId);
    }

    private async Task<IPhoto?> LoadPhotoAsync(long? photoId)
    {
        if (photoId is not > 0)
        {
            return null;
        }

        var photoReadModel = await photoAppService.GetAsync(photoId.Value);
        if (photoReadModel == null)
        {
            return null;
        }

        var converted = layeredPhotoService.GetConverter(Layers.LayerLatest).ToPhoto(photoReadModel);
        return converted is TPhoto ? converted : null;
    }

    private async Task<string?> ResolveMessageAuthorAsync(IChannelReadModel channel, IMessageReadModel message)
    {
        if (!string.IsNullOrWhiteSpace(message.PostAuthor))
        {
            return message.PostAuthor;
        }

        if (message.Post || channel.Broadcast)
        {
            return channel.Title;
        }

        if (message.SenderUserId > 0)
        {
            var sender = await userAppService.GetAsync((long?)message.SenderUserId);
            if (sender != null)
            {
                var name = FormatUserName(sender);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    return name;
                }
            }
        }

        return channel.Title;
    }

    private string DecryptMessageText(IMessageReadModel message)
    {
        if (!string.IsNullOrEmpty(message.Message))
        {
            return message.Message;
        }

        if (message.EncryptedData is { Length: > 0 } encrypted && messageEncryptionHelper.IsEnabled)
        {
            try
            {
                return messageEncryptionHelper.Decrypt(message.OwnerPeerId, message.MessageId, encrypted);
            }
            catch
            {
                return string.Empty;
            }
        }

        return string.Empty;
    }

    private static IMessageMedia? ExtractMessageMedia(IMessageReadModel message)
    {
        if (message.Media2 != null)
        {
            return message.Media2;
        }

        if (message.Media is { Length: > 0 })
        {
            try
            {
                return message.Media.ToTObject<IMessageMedia>();
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    private static bool IsAlbumVideoOrAnimation(TDocument doc)
    {
        if (doc.Attributes == null)
        {
            return false;
        }

        foreach (var attr in doc.Attributes)
        {
            if (attr is TDocumentAttributeVideo v)
            {
                return !v.RoundMessage;
            }

            if (attr is TDocumentAttributeAnimated)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAnimationDocument(TDocument doc) =>
        doc.Attributes?.OfType<TDocumentAttributeAnimated>().Any() == true;

    private static Schema.TWebPage CreateBaseWebPage(
        ParsedTelegramLink link,
        string type,
        string? siteName,
        string? title,
        string? description,
        IPhoto? photo = null,
        IDocument? document = null,
        string? author = null)
    {
        return new Schema.TWebPage
        {
            Url = link.CanonicalUrl,
            DisplayUrl = link.DisplayUrl,
            Type = type,
            SiteName = Truncate(siteName, MaxSiteNameLength),
            Title = Truncate(title, MaxTitleLength),
            Description = description == string.Empty ? string.Empty : Truncate(description, MaxDescriptionLength),
            Author = Truncate(author, MaxSiteNameLength),
            Photo = photo,
            Document = document,
            HasLargeMedia = false
        };
    }

    internal static int ComputeInternalWebPageHash(Schema.TWebPage page)
    {
        using var ms = new MemoryStream();
        void WriteString(string? s)
        {
            var bytes = Encoding.UTF8.GetBytes(s ?? string.Empty);
            ms.Write(BitConverter.GetBytes(bytes.Length));
            ms.Write(bytes);
        }

        WriteString(page.Url);
        WriteString(page.DisplayUrl);
        WriteString(page.Type);
        WriteString(page.SiteName);
        WriteString(page.Title);
        WriteString(page.Description);
        WriteString(page.Author);
        ms.Write(BitConverter.GetBytes((page.Photo as TPhoto)?.Id ?? 0L));
        ms.Write(BitConverter.GetBytes((page.Document as TDocument)?.Id ?? 0L));
        ms.WriteByte(page.HasLargeMedia ? (byte)1 : (byte)0);
        ms.WriteByte(page.VideoCoverPhoto ? (byte)1 : (byte)0);

        if (page.CachedPage is TPage cached)
        {
            ms.Write(BitConverter.GetBytes(cached.Blocks?.Count ?? 0));
            foreach (var p in cached.Photos?.OfType<TPhoto>() ?? [])
            {
                ms.Write(BitConverter.GetBytes(p.Id));
            }

            foreach (var d in cached.Documents?.OfType<TDocument>() ?? [])
            {
                ms.Write(BitConverter.GetBytes(d.Id));
            }
        }

        if (page.Attributes is { Count: > 0 })
        {
            foreach (var attr in page.Attributes)
            {
                switch (attr)
                {
                    case TWebPageAttributeUniqueStarGift { Gift: TStarGiftUnique ug }:
                        ms.Write(BitConverter.GetBytes(ug.Id));
                        WriteString(ug.Slug);
                        ms.Write(BitConverter.GetBytes(ug.Num));
                        ms.Write(BitConverter.GetBytes((ug.OwnerId as TPeerUser)?.UserId ?? (ug.OwnerId as TPeerChannel)?.ChannelId ?? 0L));
                        ms.WriteByte(ug.Burned ? (byte)1 : (byte)0);
                        break;
                    case TWebPageAttributeStarGiftCollection col:
                        ms.Write(BitConverter.GetBytes(col.Icons?.Count ?? 0));
                        foreach (var d in col.Icons?.OfType<TDocument>() ?? [])
                        {
                            ms.Write(BitConverter.GetBytes(d.Id));
                        }
                        break;
                    case TWebPageAttributeStarGiftAuction auc:
                        ms.Write(BitConverter.GetBytes((auc.Gift as TStarGift)?.Id ?? 0L));
                        ms.Write(BitConverter.GetBytes(auc.EndDate));
                        break;
                    case TWebPageAttributeStickerSet ss:
                        ms.WriteByte((byte)((ss.Emojis ? 1 : 0) | (ss.TextColor ? 2 : 0)));
                        foreach (var d in ss.Stickers?.OfType<TDocument>() ?? [])
                        {
                            ms.Write(BitConverter.GetBytes(d.Id));
                        }
                        break;
                    case TWebPageAttributeStory st:
                        ms.Write(BitConverter.GetBytes((st.Peer as TPeerUser)?.UserId ?? (st.Peer as TPeerChannel)?.ChannelId ?? 0L));
                        ms.Write(BitConverter.GetBytes(st.Id));
                        ms.Write(BitConverter.GetBytes((st.Story as TStoryItem)?.Date ?? 0));
                        break;
                    case TWebPageAttributeTheme th:
                        foreach (var d in th.Documents?.OfType<TDocument>() ?? [])
                        {
                            ms.Write(BitConverter.GetBytes(d.Id));
                        }
                        ms.Write(BitConverter.GetBytes((th.Settings as TThemeSettings)?.AccentColor ?? 0));
                        break;
                    case TWebPageAttributeAiComposeTone tone:
                        ms.Write(BitConverter.GetBytes(tone.EmojiId));
                        break;
                }
            }
        }

        var digest = SHA256.HashData(ms.ToArray());
        var parts = new long[5];
        parts[0] = page.Id;
        for (var i = 0; i < 4; i++)
        {
            parts[1 + i] = BitConverter.ToInt64(digest, i * 8);
        }

        var h64 = (ulong)VectorHashHelper.ComputeNonZeroHash(parts);
        var folded = (int)((h64 ^ (h64 >> 32)) & 0x7FFFFFFFUL);
        return folded == 0 ? 1 : folded;
    }

    internal static bool IsValidHexColorWallpaperSpec(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment))
        {
            return false;
        }

        var parts = segment.Split(['-', '~']);
        if (parts.Length is < 1 or > 4)
        {
            return false;
        }

        foreach (var part in parts)
        {
            if (part.Length != 6 || !HexColorRegex().IsMatch(part))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsPhoneCandidate(string value)
    {
        var digits = 0;
        foreach (var ch in value)
        {
            if (char.IsAsciiDigit(ch))
            {
                digits++;
            }
            else if (ch is not ('-' or ' ' or '(' or ')'))
            {
                return false;
            }
        }

        return digits is >= 7 and <= 15;
    }

    private static string FormatUserName(IUserReadModel user)
    {
        var name = string.IsNullOrWhiteSpace(user.LastName)
            ? user.FirstName
            : $"{user.FirstName} {user.LastName}".Trim();
        return !string.IsNullOrWhiteSpace(name)
            ? name
            : !string.IsNullOrWhiteSpace(user.UserName) ? $"@{user.UserName}" : "User";
    }

    private static string? FormatParticipantsCount(int? participantsCount, bool broadcast)
    {
        if (participantsCount is not > 0)
        {
            return null;
        }

        var count = participantsCount.Value;
        return broadcast
            ? (count == 1 ? "1 subscriber" : $"{count} subscribers")
            : (count == 1 ? "1 member" : $"{count} members");
    }

    private static string? Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private static long ReadInt64(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var val) || val.IsBsonNull)
        {
            return 0;
        }

        return val.BsonType switch
        {
            BsonType.Int64 => val.AsInt64,
            BsonType.Int32 => val.AsInt32,
            BsonType.Double => (long)val.AsDouble,
            _ => 0
        };
    }

    private static int ReadInt32(BsonDocument doc, string field) => (int)ReadInt64(doc, field);

    [GeneratedRegex(@"^[0-9A-Fa-f]{6}$", RegexOptions.CultureInvariant)]
    private static partial Regex HexColorRegex();
}
