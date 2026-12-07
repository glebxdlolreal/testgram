using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Hashing;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.WallPapers;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Services.Themes;

/// <inheritdoc />
public sealed class ChatThemeService(
    IMongoDatabase database,
    IWallPaperCatalog wallPaperCatalog,
    IMessageAppService messageAppService,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IUserConverterService userConverterService,
    IChatConverterService chatConverterService,
    ILogger<ChatThemeService> logger) : IChatThemeService, ITransientDependency
{
    private const string ChatThemesCollection = "chat_themes";
    private const string UserChatThemesCollection = "user_chat_themes";
    private const string UniqueStarGiftsCollection = "unique-star-gifts";
    private const string StarGiftsCollection = "star-gifts";
    private const int DefaultGiftThemesLimit = 50;
    private const int MaxGiftThemesLimit = 100;

    private IMongoCollection<BsonDocument> ChatThemes => database.GetCollection<BsonDocument>(ChatThemesCollection);
    private IMongoCollection<BsonDocument> UserChatThemes => database.GetCollection<BsonDocument>(UserChatThemesCollection);
    private IMongoCollection<UniqueStarGiftDocument> UniqueGifts => database.GetCollection<UniqueStarGiftDocument>(UniqueStarGiftsCollection);
    private IMongoCollection<StarGiftDocument> GiftTypes => database.GetCollection<StarGiftDocument>(StarGiftsCollection);

    public async Task<MyTelegram.Schema.Account.IThemes> GetChatThemesAsync(long selfUserId, long hash)
    {
        var themes = await LoadChatThemesAsync(selfUserId);
        var computedHash = ComputeChatThemesHash(themes);

        if (hash != 0 && computedHash != 0 && hash == computedHash)
        {
            return new MyTelegram.Schema.Account.TThemesNotModified();
        }

        return new MyTelegram.Schema.Account.TThemes
        {
            Hash = computedHash,
            Themes = themes
        };
    }

    public async Task<bool> IsValidEmoticonAsync(string emoticon)
    {
        if (string.IsNullOrWhiteSpace(emoticon))
        {
            return false;
        }

        var count = await ChatThemes.CountDocumentsAsync(Builders<BsonDocument>.Filter.Empty);
        if (count > 0)
        {
            return await ChatThemes
                .Find(Builders<BsonDocument>.Filter.Eq("Emoticon", emoticon))
                .AnyAsync();
        }

        return GetFallbackThemes()
            .OfType<MyTelegram.Schema.TTheme>()
            .Any(t => string.Equals(t.Emoticon, emoticon, StringComparison.Ordinal));
    }

    public async Task<MyTelegram.Schema.Account.IChatThemes> GetUniqueGiftChatThemesAsync(
        IRequestInput input,
        string offset,
        int limit,
        long hash)
    {
        var ownedUniques = await UniqueGifts
            .Find(d => d.OwnerUserId == input.UserId && d.OwnerChannelId == 0 && !d.Burned)
            .SortByDescending(d => d.Date)
            .ThenByDescending(d => d.UniqueId)
            .ToListAsync();

        if (ownedUniques.Count == 0)
        {
            // Never return chatThemesNotModified on an empty list with hash == 0 (TDLib treats that as a 500 error).
            return new MyTelegram.Schema.Account.TChatThemes
            {
                Hash = 0,
                Themes = new TVector<MyTelegram.Schema.IChatTheme>(),
                Chats = new TVector<MyTelegram.Schema.IChat>(),
                Users = new TVector<MyTelegram.Schema.IUser>()
            };
        }

        // Batch-load gift types so NFTs inherit themes released on their gift type.
        var giftIds = ownedUniques.Select(u => u.GiftId).Distinct().ToList();
        var giftTypeList = await GiftTypes
            .Find(Builders<StarGiftDocument>.Filter.In(g => g.GiftId, giftIds))
            .ToListAsync();
        var giftTypeById = giftTypeList
            .GroupBy(g => g.GiftId)
            .ToDictionary(g => g.Key, g => g.First());

        var allEligible = new List<(UniqueStarGiftDocument Unique, TVector<MyTelegram.Schema.IThemeSettings> Settings)>();
        foreach (var unique in ownedUniques)
        {
            giftTypeById.TryGetValue(unique.GiftId, out var giftType);
            if (!unique.ThemeAvailable && !(giftType?.ThemeAvailable ?? false))
            {
                continue;
            }

            var themeSettings = StarGiftThemeHelper.LoadThemeSettings(unique, giftType);
            if (themeSettings == null || themeSettings.Count == 0)
            {
                continue;
            }

            allEligible.Add((unique, themeSettings));
        }

        if (allEligible.Count == 0)
        {
            return new MyTelegram.Schema.Account.TChatThemes
            {
                Hash = 0,
                Themes = new TVector<MyTelegram.Schema.IChatTheme>(),
                Chats = new TVector<MyTelegram.Schema.IChat>(),
                Users = new TVector<MyTelegram.Schema.IUser>()
            };
        }

        var computedHash = ComputeUniqueGiftThemesHash(allEligible);
        if (string.IsNullOrEmpty(offset) && hash != 0 && computedHash != 0 && hash == computedHash)
        {
            return new MyTelegram.Schema.Account.TChatThemesNotModified();
        }

        var startIndex = 0;
        if (!string.IsNullOrWhiteSpace(offset) && int.TryParse(offset, out var parsed) && parsed >= 0)
        {
            startIndex = parsed;
        }

        var pageSize = limit switch
        {
            <= 0 => DefaultGiftThemesLimit,
            > MaxGiftThemesLimit => MaxGiftThemesLimit,
            _ => limit
        };

        var page = startIndex < allEligible.Count
            ? allEligible.Skip(startIndex).Take(pageSize).ToList()
            : [];
        var nextOffset = startIndex + page.Count < allEligible.Count
            ? (startIndex + page.Count).ToString()
            : null;

        var themes = new TVector<MyTelegram.Schema.IChatTheme>();
        var userIds = new HashSet<long>();
        var channelIds = new HashSet<long>();

        foreach (var (unique, themeSettings) in page)
        {
            CollectGiftReferencedPeers(unique, userIds, channelIds);
            var tlGift = UniqueStarGiftHelper.ToTl(unique, themeAvailableOverride: true);
            themes.Add(new MyTelegram.Schema.TChatThemeUniqueGift
            {
                Gift = tlGift,
                ThemeSettings = themeSettings
            });
        }

        var users = new TVector<MyTelegram.Schema.IUser>();
        if (userIds.Count > 0)
        {
            var resolvedUsers = await userConverterService.GetUserListAsync(input, userIds.ToList(), layer: input.Layer);
            foreach (var u in resolvedUsers)
            {
                users.Add(u);
            }
        }

        var chats = new TVector<MyTelegram.Schema.IChat>();
        if (channelIds.Count > 0)
        {
            var resolvedChannels = await chatConverterService.GetChannelListAsync(input, channelIds.ToList(), layer: input.Layer);
            foreach (var c in resolvedChannels)
            {
                chats.Add(c);
            }
        }

        return new MyTelegram.Schema.Account.TChatThemes
        {
            Hash = computedHash,
            Themes = themes,
            Chats = chats,
            Users = users,
            NextOffset = nextOffset
        };
    }

    public async Task<MyTelegram.Schema.IUpdates> SetChatThemeAsync(
        IRequestInput input,
        MyTelegram.Schema.IInputPeer inputPeer,
        MyTelegram.Schema.IInputChatTheme inputTheme)
    {
        await accessHashHelper.CheckAccessHashAsync(input, inputPeer);

        var peer = peerHelper.GetPeer(inputPeer, input.UserId);
        var isChannel = peer.PeerType == PeerType.Channel;
        var isPrivate = peer.PeerType is PeerType.User or PeerType.Self;

        if (!isChannel && !isPrivate)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (isChannel)
        {
            var channel = await channelAppService.GetAsync((long?)peer.PeerId);
            if (channel == null)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }

            await channelAdminRightsChecker.CheckAdminRightAsync(peer.PeerId, input.UserId, p => p.ChangeInfo);
        }
        else
        {
            var targetUser = await userAppService.GetAsync(peer.PeerId);
            if (targetUser == null)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }
        }

        string? newEmoticon = null;
        string? newGiftSlug = null;
        UniqueStarGiftDocument? newGiftDoc = null;
        TVector<MyTelegram.Schema.IThemeSettings>? newGiftSettings = null;
        var isClear = false;

        switch (inputTheme)
        {
            case MyTelegram.Schema.TInputChatThemeEmpty:
                isClear = true;
                break;

            case MyTelegram.Schema.TInputChatTheme emojiTheme:
                if (string.IsNullOrWhiteSpace(emojiTheme.Emoticon) ||
                    !await IsValidEmoticonAsync(emojiTheme.Emoticon))
                {
                    RpcErrors.RpcErrors400.EmojiInvalid.ThrowRpcError();
                }

                newEmoticon = emojiTheme.Emoticon;
                break;

            case MyTelegram.Schema.TInputChatThemeUniqueGift giftTheme:
                // Spec: groups and channels can only use emoji-based themes.
                if (isChannel)
                {
                    RpcErrors.RpcErrors400.ThemeInvalid.ThrowRpcError();
                }

                if (string.IsNullOrWhiteSpace(giftTheme.Slug))
                {
                    RpcErrors.RpcErrors400.StargiftSlugInvalid.ThrowRpcError();
                }

                newGiftSlug = giftTheme.Slug.Trim();
                newGiftDoc = await UniqueGifts
                    .Find(d => d.Slug == newGiftSlug)
                    .FirstOrDefaultAsync();

                if (newGiftDoc == null || newGiftDoc.Burned)
                {
                    RpcErrors.RpcErrors400.StargiftSlugInvalid.ThrowRpcError();
                }

                if (newGiftDoc!.OwnerUserId != input.UserId || newGiftDoc.OwnerChannelId != 0)
                {
                    RpcErrors.RpcErrors400.ThemeInvalid.ThrowRpcError();
                }

                var giftType = await GiftTypes
                    .Find(g => g.GiftId == newGiftDoc.GiftId)
                    .FirstOrDefaultAsync();
                if (!newGiftDoc.ThemeAvailable && !(giftType?.ThemeAvailable ?? false))
                {
                    RpcErrors.RpcErrors400.ThemeInvalid.ThrowRpcError();
                }

                newGiftSettings = StarGiftThemeHelper.LoadThemeSettings(newGiftDoc, giftType);
                if (newGiftSettings == null || newGiftSettings.Count == 0)
                {
                    RpcErrors.RpcErrors400.ThemeInvalid.ThrowRpcError();
                }

                break;

            default:
                RpcErrors.RpcErrors400.ThemeInvalid.ThrowRpcError();
                break;
        }

        // Check current theme to enforce EMOJI_NOT_MODIFIED and track any previous gift theme to unbind.
        var current = await LoadRawChatThemeAsync(input.UserId, peer);
        var currentEmoticon = GetString(current, "Emoticon");
        var currentGiftSlug = GetString(current, "GiftSlug");

        var unchanged =
            (isClear && string.IsNullOrEmpty(currentEmoticon) && string.IsNullOrEmpty(currentGiftSlug)) ||
            (!string.IsNullOrEmpty(newEmoticon) && string.Equals(currentEmoticon, newEmoticon, StringComparison.Ordinal)) ||
            (!string.IsNullOrEmpty(newGiftSlug) && string.Equals(currentGiftSlug, newGiftSlug, StringComparison.Ordinal));

        if (unchanged)
        {
            RpcErrors.RpcErrors400.EmojiNotModified.ThrowRpcError();
        }

        // If this chat previously used a different collectible gift theme, unbind that gift's theme_peer.
        if (!string.IsNullOrEmpty(currentGiftSlug) &&
            !string.Equals(currentGiftSlug, newGiftSlug, StringComparison.Ordinal))
        {
            await UnsetGiftThemePeerAsync(currentGiftSlug);
        }

        // A collectible gift theme can only be active in one chat at a time:
        // applying it here automatically removes it from the previous chat.
        if (!string.IsNullOrEmpty(newGiftSlug) && newGiftDoc != null)
        {
            await RemoveGiftThemeFromPreviousChatAsync(newGiftDoc);

            await UniqueGifts.UpdateOneAsync(
                d => d.Id == newGiftDoc.Id,
                Builders<UniqueStarGiftDocument>.Update
                    .Set(d => d.ThemePeerType, (int)peer.PeerType)
                    .Set(d => d.ThemePeerId, peer.PeerId)
                    .Set(d => d.ThemeOwnerUserId, input.UserId));

            newGiftDoc.ThemePeerType = (int)peer.PeerType;
            newGiftDoc.ThemePeerId = peer.PeerId;
            newGiftDoc.ThemeOwnerUserId = input.UserId;
        }

        // Persist theme in user_chat_themes (never write eventflow-dialogreadmodel directly).
        await SaveChatThemeRowsAsync(input.UserId, peer, isClear, newEmoticon, newGiftSlug);

        // Emit messageActionSetChatTheme service message via event sourcing.
        MyTelegram.Schema.IChatTheme actionTheme;
        if (!string.IsNullOrEmpty(newEmoticon))
        {
            actionTheme = new MyTelegram.Schema.TChatTheme { Emoticon = newEmoticon };
        }
        else if (!string.IsNullOrEmpty(newGiftSlug) && newGiftDoc != null && newGiftSettings != null)
        {
            actionTheme = new MyTelegram.Schema.TChatThemeUniqueGift
            {
                Gift = UniqueStarGiftHelper.ToTl(newGiftDoc, themeAvailableOverride: true),
                ThemeSettings = newGiftSettings
            };
        }
        else
        {
            actionTheme = new MyTelegram.Schema.TChatTheme { Emoticon = string.Empty };
        }

        var action = new MyTelegram.Schema.TMessageActionSetChatTheme
        {
            Theme = actionTheme
        };

        var sendInput = new SendMessageInput(
            input.ToRequestInfo(),
            input.UserId,
            peer,
            string.Empty,
            Random.Shared.NextInt64(),
            sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text,
            messageAction: action);

        await messageAppService.SendMessageAsync([sendInput]);

        // MessageDomainEventHandler replies to the caller's RPC with the real TUpdates
        // (UpdateMessageID + UpdateNewMessage/UpdateNewChannelMessage containing
        // MessageService(MessageActionSetChatTheme) plus resolved users/chats).
        return null!;
    }

    public async Task<MyTelegram.Schema.IChatTheme?> GetUserChatThemeAsync(long selfUserId, long targetUserId)
    {
        var peer = selfUserId == targetUserId
            ? new Peer(PeerType.Self, selfUserId)
            : new Peer(PeerType.User, targetUserId);

        var themeDoc = await LoadRawChatThemeAsync(selfUserId, peer);
        if (themeDoc == null)
        {
            return null;
        }

        var emoticon = GetString(themeDoc, "Emoticon");
        if (!string.IsNullOrEmpty(emoticon))
        {
            return new MyTelegram.Schema.TChatTheme { Emoticon = emoticon };
        }

        var giftSlug = GetString(themeDoc, "GiftSlug");
        if (!string.IsNullOrEmpty(giftSlug))
        {
            var unique = await UniqueGifts
                .Find(d => d.Slug == giftSlug)
                .FirstOrDefaultAsync();
            if (unique == null || unique.Burned)
            {
                return null;
            }

            // Ensure the collectible is still owned by one of the chat participants.
            if (unique.OwnerUserId != selfUserId && unique.OwnerUserId != targetUserId)
            {
                return null;
            }

            var giftType = await GiftTypes
                .Find(g => g.GiftId == unique.GiftId)
                .FirstOrDefaultAsync();
            if (!unique.ThemeAvailable && !(giftType?.ThemeAvailable ?? false))
            {
                return null;
            }

            var themeSettings = StarGiftThemeHelper.LoadThemeSettings(unique, giftType);
            if (themeSettings == null || themeSettings.Count == 0)
            {
                return null;
            }

            return new MyTelegram.Schema.TChatThemeUniqueGift
            {
                Gift = UniqueStarGiftHelper.ToTl(unique, themeAvailableOverride: true),
                ThemeSettings = themeSettings
            };
        }

        return null;
    }

    public async Task<string?> GetChannelThemeEmoticonAsync(long channelId)
    {
        var doc = await LoadRawChatThemeAsync(0, new Peer(PeerType.Channel, channelId));
        var emoticon = GetString(doc, "Emoticon");
        return string.IsNullOrEmpty(emoticon) ? null : emoticon;
    }

    public async Task ClearGiftThemeForGiftAsync(string giftSlug)
    {
        if (string.IsNullOrWhiteSpace(giftSlug))
        {
            return;
        }

        await UnsetGiftThemePeerAsync(giftSlug);
        await UserChatThemes.DeleteManyAsync(Builders<BsonDocument>.Filter.Eq("GiftSlug", giftSlug));
    }

    private async Task RemoveGiftThemeFromPreviousChatAsync(UniqueStarGiftDocument giftDoc)
    {
        // Delete any user_chat_themes rows referencing this gift slug (covers both participants of the old chat).
        await UserChatThemes.DeleteManyAsync(Builders<BsonDocument>.Filter.Eq("GiftSlug", giftDoc.Slug));
    }

    private Task UnsetGiftThemePeerAsync(string giftSlug)
    {
        return UniqueGifts.UpdateOneAsync(
            d => d.Slug == giftSlug,
            Builders<UniqueStarGiftDocument>.Update
                .Set(d => d.ThemePeerType, (int?)null)
                .Set(d => d.ThemePeerId, (long?)null)
                .Set(d => d.ThemeOwnerUserId, (long?)null));
    }

    private async Task<BsonDocument?> LoadRawChatThemeAsync(long selfUserId, Peer peer)
    {
        var f = Builders<BsonDocument>.Filter;
        FilterDefinition<BsonDocument> filter;

        if (peer.PeerType == PeerType.Channel)
        {
            filter = f.And(
                f.Eq("PeerType", (int)PeerType.Channel),
                f.Eq("PeerId", peer.PeerId));
        }
        else if (peer.PeerType == PeerType.Self || peer.PeerId == selfUserId)
        {
            filter = f.And(
                f.Eq("UserId", selfUserId),
                f.Eq("PeerId", selfUserId),
                f.In("PeerType", [(int)PeerType.Self, (int)PeerType.User]));
        }
        else
        {
            // Private 1-on-1 chats are shared between both participants; checking both directions
            // also keeps legacy one-sided rows readable until overwritten or cleared.
            filter = f.Or(
                f.And(f.Eq("UserId", selfUserId), f.Eq("PeerType", (int)PeerType.User), f.Eq("PeerId", peer.PeerId)),
                f.And(f.Eq("UserId", peer.PeerId), f.Eq("PeerType", (int)PeerType.User), f.Eq("PeerId", selfUserId)));
        }

        return await UserChatThemes
            .Find(filter)
            .Sort(Builders<BsonDocument>.Sort.Descending("UpdatedAt"))
            .FirstOrDefaultAsync();
    }

    private async Task SaveChatThemeRowsAsync(
        long callerUserId,
        Peer peer,
        bool isClear,
        string? emoticon,
        string? giftSlug)
    {
        var f = Builders<BsonDocument>.Filter;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        if (peer.PeerType == PeerType.Channel)
        {
            var channelFilter = f.And(
                f.Eq("PeerType", (int)PeerType.Channel),
                f.Eq("PeerId", peer.PeerId));

            await UserChatThemes.DeleteManyAsync(channelFilter);
            if (!isClear)
            {
                await UserChatThemes.InsertOneAsync(BuildChatThemeRow(
                    ownerUserId: 0,
                    peerType: PeerType.Channel,
                    peerId: peer.PeerId,
                    emoticon: emoticon,
                    giftSlug: null,
                    updatedAt: now));
            }

            return;
        }

        if (peer.PeerType == PeerType.Self || peer.PeerId == callerUserId)
        {
            var selfFilter = f.And(
                f.Eq("UserId", callerUserId),
                f.Eq("PeerId", callerUserId),
                f.In("PeerType", [(int)PeerType.Self, (int)PeerType.User]));

            await UserChatThemes.DeleteManyAsync(selfFilter);
            if (!isClear)
            {
                await UserChatThemes.InsertOneAsync(BuildChatThemeRow(
                    ownerUserId: callerUserId,
                    peerType: PeerType.Self,
                    peerId: callerUserId,
                    emoticon: emoticon,
                    giftSlug: giftSlug,
                    updatedAt: now));
            }

            return;
        }

        // 1-on-1 private chat: write symmetrically for both participants so both see userFull.theme.
        var bothSidesFilter = f.Or(
            f.And(f.Eq("UserId", callerUserId), f.Eq("PeerType", (int)PeerType.User), f.Eq("PeerId", peer.PeerId)),
            f.And(f.Eq("UserId", peer.PeerId), f.Eq("PeerType", (int)PeerType.User), f.Eq("PeerId", callerUserId)));

        await UserChatThemes.DeleteManyAsync(bothSidesFilter);
        if (!isClear)
        {
            await UserChatThemes.InsertManyAsync(
            [
                BuildChatThemeRow(callerUserId, PeerType.User, peer.PeerId, emoticon, giftSlug, now),
                BuildChatThemeRow(peer.PeerId, PeerType.User, callerUserId, emoticon, giftSlug, now)
            ]);
        }
    }

    private static BsonDocument BuildChatThemeRow(
        long ownerUserId,
        PeerType peerType,
        long peerId,
        string? emoticon,
        string? giftSlug,
        long updatedAt)
    {
        var doc = new BsonDocument
        {
            ["_id"] = $"{ownerUserId}:{(int)peerType}:{peerId}",
            ["UserId"] = ownerUserId,
            ["PeerType"] = (int)peerType,
            ["PeerId"] = peerId,
            ["UpdatedAt"] = updatedAt
        };

        if (!string.IsNullOrEmpty(emoticon))
        {
            doc["Emoticon"] = emoticon;
        }

        if (!string.IsNullOrEmpty(giftSlug))
        {
            doc["GiftSlug"] = giftSlug;
        }

        return doc;
    }

    private async Task<TVector<MyTelegram.Schema.ITheme>> LoadChatThemesAsync(long selfUserId)
    {
        var themes = new TVector<MyTelegram.Schema.ITheme>();
        var themeDocs = await ChatThemes.Find(Builders<BsonDocument>.Filter.Empty).ToListAsync();

        foreach (var doc in themeDocs)
        {
            var emoticon = GetString(doc, "Emoticon") ?? string.Empty;
            var settingsArray = doc.Contains("Settings") && doc["Settings"].IsBsonArray
                ? doc["Settings"].AsBsonArray
                : null;
            var settings = await ThemeSettingsSerializer.DeserializeAsync(
                wallPaperCatalog,
                settingsArray,
                selfUserId,
                fallbackEmoticon: emoticon);

            themes.Add(new MyTelegram.Schema.TTheme
            {
                ForChat = !doc.Contains("ForChat") || doc["ForChat"].ToBoolean(),
                Creator = doc.Contains("Creator") && !doc["Creator"].IsBsonNull && doc["Creator"].ToBoolean(),
                Default = doc.Contains("Default") && !doc["Default"].IsBsonNull && doc["Default"].ToBoolean(),
                Id = doc["ThemeId"].ToInt64(),
                AccessHash = doc["AccessHash"].ToInt64(),
                Slug = GetString(doc, "Slug") ?? $"chat-theme-{emoticon}",
                Title = GetString(doc, "Title") ?? $"{emoticon} Chat Theme",
                Emoticon = emoticon,
                Settings = settings
            });
        }

        if (themes.Count == 0)
        {
            logger.LogDebug("chat_themes collection is empty; serving built-in fallback chat themes");
            themes = GetFallbackThemes();
        }

        return themes;
    }

    private static void CollectGiftReferencedPeers(
        UniqueStarGiftDocument doc,
        HashSet<long> userIds,
        HashSet<long> channelIds)
    {
        if (doc.OwnerUserId > 0) userIds.Add(doc.OwnerUserId);
        if (doc.OwnerChannelId > 0) channelIds.Add(doc.OwnerChannelId);

        if (!doc.OriginalDetailsDropped)
        {
            if (doc.OriginalRecipientUserId > 0) userIds.Add(doc.OriginalRecipientUserId);
            if (!doc.NameHidden && doc.FromUserId > 0) userIds.Add(doc.FromUserId);
        }

        if (doc.ThemePeerId is > 0)
        {
            if (doc.ThemePeerType == (int)PeerType.Channel)
            {
                channelIds.Add(doc.ThemePeerId.Value);
            }
            else
            {
                userIds.Add(doc.ThemePeerId.Value);
            }
        }
    }

    public static long ComputeChatThemesHash(IEnumerable<MyTelegram.Schema.ITheme> themes)
    {
        var values = new List<long>();
        foreach (var theme in themes.OfType<MyTelegram.Schema.TTheme>().OrderBy(x => x.Id))
        {
            values.Add(theme.Id);
            values.Add(theme.AccessHash);
            values.Add(ThemeFormatHelper.StableTextHash($"{theme.Slug}\n{theme.Title}\n{theme.Emoticon}"));
            ThemeSettingsSerializer.AppendHashInputs(values, theme.Settings);
        }

        return values.Count == 0 ? 0 : VectorHashHelper.ComputeNonZeroHash(values);
    }

    private static long ComputeUniqueGiftThemesHash(
        IReadOnlyList<(UniqueStarGiftDocument Unique, TVector<MyTelegram.Schema.IThemeSettings> Settings)> items)
    {
        if (items.Count == 0)
        {
            return 0;
        }

        var values = new List<long>();
        foreach (var (unique, settings) in items)
        {
            values.Add(unique.UniqueId);
            values.Add(unique.GiftId);
            values.Add(ThemeFormatHelper.StableTextHash(unique.Slug));
            values.Add(unique.ThemePeerType ?? -1);
            values.Add(unique.ThemePeerId ?? 0);
            ThemeSettingsSerializer.AppendHashInputs(values, settings);
        }

        return VectorHashHelper.ComputeNonZeroHash(values);
    }

    private static TVector<MyTelegram.Schema.ITheme> GetFallbackThemes()
    {
        return new TVector<MyTelegram.Schema.ITheme>
        {
            CreateChatTheme("🏠", 0x3390ec, 0x4fa8f5, [0x3390ec, 0x6fb1f6, 0x8ac5f8, 0xa5d8fa], 0x2b7ec1, [0x2b7ec1, 0x3d8fd1, 0x4fa0e1, 0x61b1f1]),
            CreateChatTheme("❤️", 0xff5da2, 0xff7ab8, [0xff5da2, 0xff7ab8, 0xff97ce, 0xffb4e4], 0xd14a85, [0xd14a85, 0xe15c97, 0xf16ea9, 0xff80bb]),
            CreateChatTheme("🌙", 0x8e7ec5, 0xa594d6, [0x8e7ec5, 0xa594d6, 0xbcaae7, 0xd3c0f8], 0x7565a3, [0x7565a3, 0x8676b4, 0x9787c5, 0xa898d6]),
            CreateChatTheme("🔥", 0xff7f50, 0xff9970, [0xff7f50, 0xff9970, 0xffb390, 0xffcdb0], 0xd66a42, [0xd66a42, 0xe67b53, 0xf68c64, 0xff9d75]),
            CreateChatTheme("⭐", 0xffc837, 0xffd557, [0xffc837, 0xffd557, 0xffe277, 0xffef97], 0xd6a72e, [0xd6a72e, 0xe6b73e, 0xf6c74e, 0xffd75e]),
            CreateChatTheme("🌸", 0xff9eb5, 0xffb4c8, [0xff9eb5, 0xffb4c8, 0xffcadb, 0xffe0ee], 0xd68599, [0xd68599, 0xe695a9, 0xf6a5b9, 0xffb5c9]),
            CreateChatTheme("🍀", 0x34c759, 0x54d779, [0x34c759, 0x54d779, 0x74e799, 0x94f7b9], 0x2ba84b, [0x2ba84b, 0x3bb85b, 0x4bc86b, 0x5bd87b]),
            CreateChatTheme("🎨", 0x9b7ff7, 0xb199f9, [0x9b7ff7, 0xb199f9, 0xc7b3fb, 0xddcdfd], 0x826bd1, [0x826bd1, 0x927be1, 0xa28bf1, 0xb29bff]),
            CreateChatTheme("🐥", 0xffd700, 0xffe433, [0xffd700, 0xffe433, 0xfff166, 0xfffe99], 0xd6b500, [0xd6b500, 0xe6c510, 0xf6d520, 0xffe530]),
            CreateChatTheme("🎮", 0x5b9cf5, 0x7bb2f7, [0x5b9cf5, 0x7bb2f7, 0x9bc8f9, 0xbbdefb], 0x4c83d1, [0x4c83d1, 0x5c93e1, 0x6ca3f1, 0x7cb3ff])
        };
    }

    private static MyTelegram.Schema.ITheme CreateChatTheme(
        string emoticon,
        int lightAccent,
        int lightOutbox,
        int[] lightColors,
        int darkAccent,
        int[] darkColors)
    {
        var settings = new TVector<MyTelegram.Schema.IThemeSettings>
        {
            new MyTelegram.Schema.TThemeSettings
            {
                BaseTheme = new MyTelegram.Schema.TBaseThemeClassic(),
                AccentColor = lightAccent,
                OutboxAccentColor = lightOutbox,
                MessageColorsAnimated = true,
                MessageColors = new TVector<int>(lightColors),
                Wallpaper = new MyTelegram.Schema.TWallPaperNoFile
                {
                    Id = 0,
                    Dark = false,
                    Settings = new MyTelegram.Schema.TWallPaperSettings
                    {
                        BackgroundColor = 0xFFFFFF,
                        Intensity = 0,
                        Emoticon = emoticon
                    }
                }
            },
            new MyTelegram.Schema.TThemeSettings
            {
                BaseTheme = new MyTelegram.Schema.TBaseThemeNight(),
                AccentColor = darkAccent,
                MessageColorsAnimated = true,
                MessageColors = new TVector<int>(darkColors),
                Wallpaper = new MyTelegram.Schema.TWallPaperNoFile
                {
                    Id = 0,
                    Dark = true,
                    Settings = new MyTelegram.Schema.TWallPaperSettings
                    {
                        BackgroundColor = 0x0F0F0F,
                        Intensity = 0,
                        Emoticon = emoticon
                    }
                }
            }
        };

        return new MyTelegram.Schema.TTheme
        {
            ForChat = true,
            Creator = false,
            Default = false,
            Id = ThemeFormatHelper.StableTextHash($"chat-theme-{emoticon}"),
            AccessHash = ThemeFormatHelper.StableTextHash($"chat-theme-access-{emoticon}"),
            Slug = $"chat-theme-{emoticon}",
            Title = $"{emoticon} Chat Theme",
            Emoticon = emoticon,
            Settings = settings
        };
    }

    private static string? GetString(BsonDocument? doc, string name) =>
        doc != null && doc.Contains(name) && !doc[name].IsBsonNull ? doc[name].AsString : null;
}
