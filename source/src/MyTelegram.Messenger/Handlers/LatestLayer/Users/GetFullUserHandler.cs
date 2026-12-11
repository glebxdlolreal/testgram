using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Business;
using MyTelegram.Messenger.Services.Impl;
using MyTelegram.Messenger.Services.PaidMessages;
using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Profile;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.Themes;
using MyTelegram.Schema;
using MyTelegram.Schema.Stories;
using TUserFull = MyTelegram.Schema.Users.TUserFull;
using Microsoft.Extensions.Logging;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Users;
/// <summary>
/// Returns extended user info by ID.
/// <para><c>See <a href="https://corefork.telegram.org/method/users.getFullUser"/> </c></para>
/// </summary>
internal sealed class GetFullUserHandler(IPeerHelper peerHelper, IQueryProcessor queryProcessor, IUserConverterService userConverterService, ILayeredService<IPeerNotifySettingsConverter> peerNotifySettingsLayeredService, IBlockCacheAppService blockCacheAppService, IPeerSettingsService peerSettingsService, IPaidMessagesPolicyService paidMessagesPolicyService, ISponsoredMessagesService sponsoredMessagesService, IPhotoAppService photoAppService, IUserAppService userAppService, IPrivacyAppService privacyAppService, IMongoDatabase mongoDatabase, IBotVerificationStore botVerificationStore, IPinnedMessageResolver pinnedMessageResolver, IAccessHashHelper2 accessHashHelper, IFromMessagePeerResolver fromMessagePeerResolver, IChatWallPaperService chatWallPaperService, IChatThemeService chatThemeService, IPeerTranslationSettingsStore peerTranslationSettings, IFileReferenceHelper fileReferenceHelper, IChatConverterService chatConverterService, IBusinessProfileService businessProfileService, IPrivateChatNoForwardsService privateChatNoForwardsService, ISavedMusicService savedMusicService, IChannelAppService channelAppService, IStoryAccessService storyAccessService, ILogger<GetFullUserHandler> logger) : RpcResultObjectHandler<MyTelegram.Schema.Users.RequestGetFullUser, MyTelegram.Schema.Users.IUserFull>
{
    protected override async Task<MyTelegram.Schema.Users.IUserFull> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Users.RequestGetFullUser obj)
    {
        var selfUserId = input.UserId;

        // inputUserFromMessage carries no access hash — only the context the user was seen in — so
        // it has to be validated against that context before the profile is handed out, otherwise
        // the caller picks any user id they like. See https://corefork.telegram.org/api/min
        if (obj.Id is TInputUserFromMessage inputUserFromMessage)
        {
            await fromMessagePeerResolver.ResolveUserIdAsync(input, inputUserFromMessage.Peer,
                inputUserFromMessage.MsgId, inputUserFromMessage.UserId);
        }
        else
        {
            await accessHashHelper.CheckAccessHashAsync(input, obj.Id);
        }

        var targetPeer = peerHelper.GetPeer(obj.Id, input.UserId);
        var targetUserId = targetPeer.PeerId;
        var userReadModel = await userAppService.GetAsync(targetPeer.PeerId);
        if (userReadModel == null)
        {
            throw new RpcException(RpcErrors.RpcErrors400.UserIdInvalid);
        }

        var privacyReadModels = await privacyAppService.GetPrivacyListAsync(targetUserId);
        var contactReadModels = await queryProcessor.ProcessAsync(new GetContactListBySelfIdAndTargetUserIdQuery(input.UserId, targetUserId));
        var myContactReadModel = contactReadModels?.FirstOrDefault(p => p.SelfUserId == selfUserId && p.TargetUserId == targetUserId);
        var targetUserContactReadModel = contactReadModels?.FirstOrDefault(p => p.SelfUserId == targetUserId && p.TargetUserId == selfUserId);
        var photoReadModels = await photoAppService.GetPhotosAsync(userReadModel, myContactReadModel);
        var peerNotifySettingsId = PeerNotifySettingsId.Create(selfUserId, targetPeer.PeerType, targetPeer.PeerId);
        var peerNotifySettingReadModel = await queryProcessor.ProcessAsync(new GetPeerNotifySettingsByIdQuery(peerNotifySettingsId.Value));
        var peerSettingsResult = await peerSettingsService.BuildAsync(input, targetPeer, input.Layer);

        var peerNotifySettings = peerNotifySettingsLayeredService.GetConverter(input.Layer).ToPeerNotifySettings(peerNotifySettingReadModel?.NotifySettings ?? PeerNotifySettings.DefaultSettings);
        var userFull = userConverterService.ToUserFull(input, userReadModel, photoReadModels, contactReadModels, privacyReadModels);
        if (userFull is Schema.TUserFull qrProfile)
            qrProfile.ShareTheme = await ShareThemeStore.ReadAsync(mongoDatabase, targetUserId, false);
        userFull.Settings = peerSettingsResult.Settings;
        userFull.NotifySettings = peerNotifySettings;
        var (isBlocked, isBlockedMyStoriesFrom) = input.UserId != targetUserId
            ? await blockCacheAppService.GetPeerBlockStateAsync(input.UserId, targetPeer.PeerId)
            : (false, false);
        var blockedByTarget = input.UserId != targetUserId &&
                              await blockCacheAppService.IsBlockedAsync(targetUserId, input.UserId);
        userFull.Blocked = isBlocked;
        if (input.UserId != targetUserId)
        {
            userFull.BlockedMyStoriesFrom = isBlockedMyStoriesFrom;
            if (blockedByTarget)
            {
                userFull.ProfilePhoto = null;
                userFull.FallbackPhoto = null;
                userFull.PhoneCallsAvailable = false;
                userFull.VideoCallsAvailable = false;
                userFull.PhoneCallsPrivate = true;
            }
            if (myContactReadModel != null)
            {
                userFull.Note = ContactNoteHelper.ToTextWithEntities(myContactReadModel.NoteText, myContactReadModel.NoteEntities);
            }

            // Per https://corefork.telegram.org/api/paid-messages: null when target does not charge,
            // 0 when caller is exempted, >0 when caller must pay.
            userFull.SendPaidMessagesStars = await paidMessagesPolicyService.GetRequiredStarsToSendAsync(input.UserId, targetUserId);
        }
        else
        {
            userFull.SendPaidMessagesStars = null;
            userFull.SponsoredEnabled = userReadModel.Premium &&
                await sponsoredMessagesService.IsSponsoredEnabledForUserAsync(input.UserId);
        }
        var user = userConverterService.ToUser(input, userReadModel, photoReadModels, myContactReadModel, targetUserContactReadModel, privacyReadModels);
        if (input.UserId != targetUserId)
        {
            if (blockedByTarget && user is TUser { Deleted: false } blockedTargetUser)
            {
                blockedTargetUser.Status = new TUserStatusEmpty();
                if (myContactReadModel?.PhotoId == null)
                {
                    blockedTargetUser.Photo = null;
                }
            }
            await userConverterService.ApplyStatusReciprocityAsync(input.UserId, [user], contactReadModels);
            if (user is TUser { Deleted: false } targetTUser)
            {
                if (myContactReadModel != null)
                {
                    var closeFriendsDoc = await mongoDatabase.GetCollection<CloseFriendDocument>("close_friends")
                        .Find(p => p.SelfUserId == input.UserId)
                        .FirstOrDefaultAsync();
                    targetTUser.CloseFriend = closeFriendsDoc?.UserIds?.Contains(targetUserId) == true;
                }

                var hiddenFilter = Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.Eq("userId", input.UserId),
                    Builders<BsonDocument>.Filter.Eq("peerId", targetUserId),
                    Builders<BsonDocument>.Filter.Eq("hidden", true),
                    Builders<BsonDocument>.Filter.Or(
                        Builders<BsonDocument>.Filter.Eq("peerType", StoryHelper.PeerTypeUser),
                        Builders<BsonDocument>.Filter.Exists("peerType", false)));
                targetTUser.StoriesHidden = await mongoDatabase.GetCollection<BsonDocument>("story_hidden_peers")
                    .Find(hiddenFilter)
                    .Limit(1)
                    .AnyAsync();
            }
        }
        await businessProfileService.FillUserFullAsync(userReadModel, userFull, input.UserId == targetUserId);
        var personalChannel = await SetPersonalChannelAsync(input, userReadModel, userFull);
        await SetCommonChatCountAsync(input, userReadModel, userFull);
        await SetStarGiftsCountAsync(targetUserId, userFull, input.UserId);
        await SetStarsRatingAsync(targetUserId, userFull, isSelf: input.UserId == targetUserId);
        await SetDisallowedGiftsAsync(targetUserId, userFull);
        await SetBotVerificationAsync(targetUserId, userFull, user);
        await SetBotInfoAsync(input, targetUserId, userFull);
        await SetUserStoriesAsync(targetUserId, userFull, user as TUser, input.UserId);
        await SetSavedMusicAsync(targetUserId, userFull, input.UserId);
        await SetChatThemeAsync(input.UserId, targetUserId, userFull);
        await SetNoForwardsAsync(input.UserId, targetUserId, userReadModel, userFull);
        await SetStarRefProgramAsync(targetUserId, userFull);
        await SetPinnedMsgIdAsync(input.UserId, targetUserId, userFull);
        await SetBotCanManageEmojiStatusAsync(input.UserId, targetUserId, userReadModel, userFull);
        await SetWallPaperAsync(input.UserId, targetUserId, userFull);

        // Whether this caller dismissed the translation popup for this chat. Per account, per peer, so
        // it belongs here rather than in UserFullMapper, which never sees who is asking.
        // See https://corefork.telegram.org/api/translation
        userFull.TranslationsDisabled =
            await peerTranslationSettings.IsDisabledAsync(input.UserId, targetPeer);

        // CRITICAL: Cast to concrete TUser for proper serialization
        // ILayeredUser interface doesn't serialize correctly in TVector
        var tUser = user as TUser;
        var usersList = new List<IUser>();
        var addedUserIds = new HashSet<long>();
        if (tUser != null)
        {
            usersList.Add(tUser);
            addedUserIds.Add(tUser.Id);
        }

        // Include users referenced by peerSettings (e.g. connected business bot).
        foreach (var extraUser in peerSettingsResult.Users)
        {
            if (extraUser is TUser extraTUser && addedUserIds.Add(extraTUser.Id))
            {
                usersList.Add(extraTUser);
            }
        }

        // Include users referenced by a collectible gift chat theme (owner, theme_peer, original sender/recipient).
        if (userFull.Theme is TChatThemeUniqueGift { Gift: TStarGiftUnique themeGift })
        {
            var themeUserIds = new HashSet<long>();
            if (themeGift.OwnerId is TPeerUser ownerPeer && !addedUserIds.Contains(ownerPeer.UserId))
                themeUserIds.Add(ownerPeer.UserId);
            if (themeGift.ThemePeer is TPeerUser themePeer && !addedUserIds.Contains(themePeer.UserId))
                themeUserIds.Add(themePeer.UserId);
            foreach (var orig in themeGift.Attributes.OfType<TStarGiftAttributeOriginalDetails>())
            {
                if (orig.SenderId is TPeerUser senderPeer && !addedUserIds.Contains(senderPeer.UserId))
                    themeUserIds.Add(senderPeer.UserId);
                if (orig.RecipientId is TPeerUser recipientPeer && !addedUserIds.Contains(recipientPeer.UserId))
                    themeUserIds.Add(recipientPeer.UserId);
            }

            if (themeUserIds.Count > 0)
            {
                var themeUsers = await userConverterService.GetUserListAsync(input, themeUserIds.ToList());
                foreach (var themeUser in themeUsers)
                {
                    if (themeUser is TUser themeTUser && addedUserIds.Add(themeTUser.Id))
                    {
                        usersList.Add(themeTUser);
                    }
                }
            }
        }

        return new TUserFull
        {
            Chats = personalChannel == null ? new TVector<IChat>() : new TVector<IChat>(personalChannel),
            FullUser = userFull,
            Users = new TVector<IUser>(usersList)
        };
    }
    
    private async Task SetUserStoriesAsync(long targetUserId, IUserFull userFull, TUser? targetUser, long requesterId)
    {
        var context = await storyAccessService.GetViewerContextAsync(requesterId, [targetUserId]);
        if (targetUserId != requesterId && context.IsBlockedBy(targetUserId))
        {
            userFull.Stories = null;
            userFull.StoriesPinnedAvailable = false;
            if (targetUser is { Deleted: false })
            {
                targetUser.StoriesMaxId = null;
                targetUser.StoriesUnavailable = true;
            }
            return;
        }

        var storyCollection = mongoDatabase.GetCollection<StoryDocument>("stories");
        var currentTime = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        
        logger.LogDebug("SetUserStoriesAsync: targetUserId={TargetUserId}, requesterId={RequesterId}, currentTime={CurrentTime}", targetUserId, requesterId, currentTime);
        
        var filter = Builders<StoryDocument>.Filter.And(
            Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerId, targetUserId),
            Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerType, 0),
            Builders<StoryDocument>.Filter.Eq(s => s.Deleted, false),
            Builders<StoryDocument>.Filter.Lte(s => s.Date, currentTime),
            Builders<StoryDocument>.Filter.Gte(s => s.ExpireDate, currentTime)
        );
        
        var allStories = await storyCollection.Find(filter)
            .SortByDescending(s => s.StoryId)
            .ToListAsync();
        var stories = storyAccessService.FilterVisible(allStories, requesterId, context);
        
        logger.LogDebug("SetUserStoriesAsync: Found {Count} visible stories for targetUserId={TargetUserId}", stories.Count, targetUserId);
        
        if (stories.Count > 0)
        {
            foreach (var story in stories)
            {
                logger.LogDebug("  Story: StoryId={StoryId}, Date={Date}, ExpireDate={ExpireDate}, OwnerPeerId={OwnerPeerId}, OwnerPeerType={OwnerPeerType}, Deleted={Deleted}, Archived={Archived}",
                    story.StoryId, story.Date, story.ExpireDate, story.OwnerPeerId, story.OwnerPeerType, story.Deleted, story.Archived);
            }
            
            var storyItems = new TVector<MyTelegram.Schema.IStoryItem>();
            foreach (var story in stories)
            {
                storyItems.Add(StoryHelper.ConvertToStoryItem(fileReferenceHelper, story, requesterId,
                    includePrivacy: targetUserId == requesterId));
            }
            
            var peerStories = new MyTelegram.Schema.TPeerStories
            {
                Peer = new MyTelegram.Schema.TPeerUser { UserId = targetUserId },
                Stories = storyItems
            };
            
            userFull.Stories = peerStories;
            if (targetUser is { Deleted: false })
            {
                var maxStory = stories[0];
                targetUser.StoriesMaxId = new TRecentStory
                {
                    MaxId = maxStory.StoryId,
                    Live = maxStory.IsLive
                };
                targetUser.StoriesUnavailable = false;
            }
            logger.LogDebug("SetUserStoriesAsync: Set Stories on userFull with {Count} story items", storyItems.Count);
        }
        else if (targetUser is { Deleted: false })
        {
            targetUser.StoriesMaxId = null;
            targetUser.StoriesUnavailable = true;
        }

        // Pinned stories remain accessible in the profile Stories/Posts tab after expiration,
        // so stories_pinned_available must check all non-deleted pinned stories regardless of ExpireDate/Archived,
        // while still honoring story privacy and blocklists.
        var hasPinnedStories = stories.Any(s => s.Pinned);
        if (!hasPinnedStories)
        {
            var pinnedFilter = Builders<StoryDocument>.Filter.And(
                Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerId, targetUserId),
                Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerType, 0),
                Builders<StoryDocument>.Filter.Eq(s => s.Deleted, false),
                Builders<StoryDocument>.Filter.Eq(s => s.Pinned, true));
            var pinnedStories = await storyCollection.Find(pinnedFilter).ToListAsync();
            hasPinnedStories = storyAccessService.FilterVisible(pinnedStories, requesterId, context).Count > 0;
        }

        userFull.StoriesPinnedAvailable = hasPinnedStories;
    }

    private async Task SetStarGiftsCountAsync(long userId, IUserFull userFull, long requesterId)
    {
        var collection = mongoDatabase.GetCollection<SavedStarGiftDocument>("saved-star-gifts");
        var filter = Builders<SavedStarGiftDocument>.Filter.Eq(d => d.OwnerUserId, userId) &
                     Builders<SavedStarGiftDocument>.Filter.Eq(d => d.OwnerChannelId, 0L) &
                     Builders<SavedStarGiftDocument>.Filter.Ne(d => d.Converted, true);
        if (userId != requesterId)
            filter &= Builders<SavedStarGiftDocument>.Filter.Eq(d => d.Saved, true);
        var count = (int)await collection.CountDocumentsAsync(filter);
        if (count > 0)
            userFull.StargiftsCount = count;
    }

    // Levels calibrated for server scale: 1k → ~1B stars across levels 1-20
    private static readonly long[] RatingLevels = [0, 1_000, 3_000, 10_000, 30_000, 100_000, 300_000, 1_000_000, 3_000_000, 10_000_000, 30_000_000, 100_000_000, 300_000_000, 1_000_000_000];

    private static (int level, long current, long? next) CalcRatingLevel(long totalStars)
    {
        // Beyond the fixed table: each level multiplies threshold by 3
        long threshold = RatingLevels[^1];
        int levelIndex = RatingLevels.Length - 1;
        while (totalStars >= threshold * 3)
        {
            threshold *= 3;
            levelIndex++;
        }
        if (totalStars < RatingLevels[^1])
        {
            for (int i = RatingLevels.Length - 1; i >= 0; i--)
                if (totalStars >= RatingLevels[i]) { levelIndex = i; break; }
            long current = RatingLevels[levelIndex];
            long? next = levelIndex + 1 < RatingLevels.Length ? RatingLevels[levelIndex + 1] : null;
            return (levelIndex + 1, current, next);
        }
        return (levelIndex + 1, threshold, threshold * 3);
    }

    private async Task SetStarsRatingAsync(long userId, IUserFull userFull, bool isSelf = false)
    {
        var userReadModel = await userAppService.GetAsync(userId);
        if (userReadModel?.Bot == true) return;
        // Check for rating override
        var overrideCollection = mongoDatabase.GetCollection<BsonDocument>("user-rating-overrides");
        var overrideDoc = await (await overrideCollection.FindAsync(new BsonDocument("UserId", userId))).FirstOrDefaultAsync();
        if (overrideDoc != null)
        {
            var overrideLevel = overrideDoc["Level"].ToInt32();
            userFull.StarsRating = new TStarsRating { Level = overrideLevel, CurrentLevelStars = 0, Stars = 0, NextLevelStars = null };
            return;
        }

        var collection = mongoDatabase.GetCollection<SavedStarGiftDocument>("saved-star-gifts");
        var pipeline = new[]
        {
            new BsonDocument("$match", new BsonDocument
            {
                { "FromUserId", userId },
                { "IsAuction", new BsonDocument("$ne", true) }
            }),
            new BsonDocument("$group", new BsonDocument { { "_id", BsonNull.Value }, { "total", new BsonDocument("$sum", "$Stars") } })
        };
        var result = await collection.AggregateAsync<BsonDocument>(pipeline);
        var doc = await result.FirstOrDefaultAsync();
        var totalStars = doc != null && doc.Contains("total") ? doc["total"].ToInt64() : 0;

        // Telegram omits stars_rating entirely until there is actual rating
        // activity. Returning an explicit level 0 / 0 stars object makes every
        // freshly registered account look like it already participates in the
        // public stars ladder.
        if (totalStars <= 0)
        {
            return;
        }

        var (level, currentLevelStars, nextLevelStars) = CalcRatingLevel(totalStars);

        userFull.StarsRating = new TStarsRating
        {
            Level = level,
            CurrentLevelStars = currentLevelStars,
            Stars = totalStars,
            NextLevelStars = nextLevelStars
        };

        // Pending rating is only exposed to self when an actual pending rating change is scheduled.
        if (isSelf)
        {
            var pendingCollection = mongoDatabase.GetCollection<BsonDocument>("user-pending-ratings");
            var pendingDoc = await pendingCollection
                .Find(Builders<BsonDocument>.Filter.Eq("UserId", userId))
                .FirstOrDefaultAsync();
            var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (pendingDoc != null &&
                pendingDoc.TryGetValue("PendingDate", out var pendingDateVal) &&
                pendingDateVal.IsInt32 &&
                pendingDateVal.AsInt32 > now &&
                pendingDoc.TryGetValue("PendingStars", out var pendingStarsVal) &&
                (pendingStarsVal.IsInt64 || pendingStarsVal.IsInt32))
            {
                var pendingStars = pendingStarsVal.ToInt64();
                var (pLevel, pCurrent, pNext) = CalcRatingLevel(pendingStars);
                userFull.StarsMyPendingRating = new TStarsRating
                {
                    Level = pLevel,
                    CurrentLevelStars = pCurrent,
                    Stars = pendingStars,
                    NextLevelStars = pNext
                };
                userFull.StarsMyPendingRatingDate = pendingDateVal.AsInt32;
            }
        }
    }

    private async Task SetDisallowedGiftsAsync(long userId, IUserFull userFull)
    {
        var gps = await queryProcessor.ProcessAsync(new GetGlobalPrivacySettingsQuery(userId));
        if (gps == null) return;
        userFull.DisplayGiftsButton = gps.DisplayGiftsButton;
        if (gps.DisallowUnlimitedStargifts || gps.DisallowLimitedStargifts || gps.DisallowUniqueStargifts || gps.DisallowPremiumGifts || gps.DisallowStargiftsFromChannels)
        {
            userFull.DisallowedGifts = new TDisallowedGiftsSettings
            {
                DisallowUnlimitedStargifts = gps.DisallowUnlimitedStargifts,
                DisallowLimitedStargifts = gps.DisallowLimitedStargifts,
                DisallowUniqueStargifts = gps.DisallowUniqueStargifts,
                DisallowPremiumGifts = gps.DisallowPremiumGifts,
                DisallowStargiftsFromChannels = gps.DisallowStargiftsFromChannels,
            };
        }
    }

    private async Task SetCommonChatCountAsync(IRequestInput input, IUserReadModel userReadModel, IUserFull userFull)
    {
        var count = await queryProcessor.ProcessAsync(new GetCommonChatCountQuery(input.UserId, userReadModel.UserId));
        userFull.CommonChatsCount = count;
    }

    /// <summary>
    /// Fills <c>personal_channel_id</c>/<c>personal_channel_message</c> and returns the channel itself:
    /// clients resolve the id against <c>users.userFull.chats</c>, so the field alone shows nothing.
    /// </summary>
    private async Task<IChat?> SetPersonalChannelAsync(IRequestInput input, IUserReadModel userReadModel, IUserFull userFull)
    {
        if (!userReadModel.PersonalChannelId.HasValue)
        {
            return null;
        }

        var channelId = userReadModel.PersonalChannelId.Value;
        var channelReadModel = await channelAppService.GetAsync((long?)channelId);
        if (channelReadModel == null || channelReadModel.IsDeleted || !channelReadModel.Broadcast)
        {
            return null;
        }

        var hasPublicUsername = !string.IsNullOrEmpty(channelReadModel.UserName) ||
            (channelReadModel.Usernames?.Any(u => u.Active && !string.IsNullOrEmpty(u.Username)) ?? false);
        if (!hasPublicUsername)
        {
            return null;
        }

        var channelTopMessageId = await queryProcessor.ProcessAsync(new GetChannelTopMessageIdQuery(channelId))
            ?? channelReadModel.TopMessageId;

        var channel = await chatConverterService.GetChannelAsync(input, channelId, true, null, throwIfNotFound: false);
        if (channel == null)
        {
            return null;
        }

        userFull.PersonalChannelId = channelId;
        userFull.PersonalChannelMessage = channelTopMessageId;
        return channel;
    }

    /// <summary>
    /// The <a href="https://corefork.telegram.org/api/bots/verification">third-party verification</a>
    /// badge of the profile being opened: the full constructor on <c>userFull</c>, the bare icon on
    /// the <c>user</c> that travels with it.
    /// </summary>
    private async Task SetBotVerificationAsync(long userId, IUserFull? userFull, IUser? user)
    {
        var doc = await botVerificationStore.GetForUserAsync(userId);
        if (doc == null || doc.Icon == 0) return;

        var bv = doc.ToBotVerification();
        if (userFull != null) userFull.BotVerification = bv;
        if (user is TUser tUser) tUser.BotVerificationIcon = doc.Icon;
    }

    /// <summary>
    /// <c>botInfo</c> of a bot profile. <c>verifier_settings</c> lives in here, and it is the flag
    /// official clients gate the whole verification UI on, so it must not replace the rest of the
    /// bot info the owner set through <c>bots.setBotInfo</c>.
    /// </summary>
    private async Task SetBotInfoAsync(IRequestInput input, long botUserId, IUserFull userFull)
    {
        var botUser = await userAppService.GetAsync(botUserId);
        if (botUser == null || !botUser.Bot || botUser.IsDeleted == true)
            return;

        var device = await queryProcessor.ProcessAsync(new GetDeviceByAuthKeyIdQuery(input.PermAuthKeyId));
        var langChain = BotCommandScopeHelper.BuildLanguageFallbackChain(device?.LangCode);

        var botInfo = new TBotInfo
        {
            UserId = botUserId,
            Commands = await GetBotCommandsAsync(botUserId, input.UserId, langChain),
            MenuButton = await GetBotMenuButtonAsync(botUserId, input.UserId)
        };

        var infoDocs = await mongoDatabase.GetCollection<BsonDocument>("bot_info")
            .Find(Builders<BsonDocument>.Filter.Eq("BotId", botUserId) &
                  Builders<BsonDocument>.Filter.In("LangCode", langChain))
            .ToListAsync();

        var orderedInfoDocs = langChain
            .Select(lang => infoDocs.FirstOrDefault(d =>
                d.TryGetValue("LangCode", out var l) && l.IsString &&
                string.Equals(l.AsString, lang, StringComparison.OrdinalIgnoreCase)))
            .Where(d => d != null)
            .Cast<BsonDocument>()
            .ToList();

        foreach (var doc in orderedInfoDocs)
        {
            if (botInfo.Description == null &&
                doc.TryGetValue("Description", out var description) && description.IsString &&
                !string.IsNullOrEmpty(description.AsString))
            {
                botInfo.Description = description.AsString;
            }

            if (botInfo.DescriptionPhoto == null && botInfo.DescriptionDocument == null &&
                doc.TryGetValue("DescriptionMedia", out var descriptionMedia) &&
                descriptionMedia.BsonType == BsonType.Binary)
            {
                // The "What can this bot do?" picture from @BotFather's /setdescriptionpic, stored as the
                // messageMedia it was sent as: a photo, or an animation document.
                var mediaBuffer = new ReadOnlyMemory<byte>(descriptionMedia.AsByteArray);
                switch (mediaBuffer.Read<IMessageMedia>())
                {
                    case TMessageMediaPhoto { Photo: { } photo }:
                        botInfo.DescriptionPhoto = photo;
                        break;
                    case TMessageMediaDocument { Document: { } document }:
                        botInfo.DescriptionDocument = document;
                        break;
                }
            }

            // Set with @BotFather's /setprivacypolicy; clients link it from the bot's profile.
            if (botInfo.PrivacyPolicyUrl == null &&
                doc.TryGetValue("PrivacyPolicyUrl", out var privacyPolicyUrl) &&
                privacyPolicyUrl.IsString && !string.IsNullOrEmpty(privacyPolicyUrl.AsString))
            {
                botInfo.PrivacyPolicyUrl = privacyPolicyUrl.AsString;
            }
        }

        // Apply localized About text when the caller has a non-default language override.
        var localizedAboutDoc = orderedInfoDocs.FirstOrDefault(d =>
            d.TryGetValue("LangCode", out var l) && l.IsString && !string.IsNullOrEmpty(l.AsString) &&
            d.TryGetValue("About", out var a) && a.IsString && !string.IsNullOrEmpty(a.AsString));
        if (localizedAboutDoc != null)
        {
            userFull.About = localizedAboutDoc["About"].AsString;
        }

        userFull.BotGroupAdminRights = await MyTelegram.Messenger.Services.Bots.BotDefaultAdminRights.GetAsync(
            mongoDatabase, botUserId, MyTelegram.Messenger.Services.Bots.BotDefaultAdminRights.Group);
        userFull.BotBroadcastAdminRights = await MyTelegram.Messenger.Services.Bots.BotDefaultAdminRights.GetAsync(
            mongoDatabase, botUserId, MyTelegram.Messenger.Services.Bots.BotDefaultAdminRights.Broadcast);

        var settings = await botVerificationStore.GetVerifierSettingsAsync(botUserId);
        if (settings != null)
        {
            botInfo.VerifierSettings = new TBotVerifierSettings
            {
                Icon = settings.Icon,
                Company = settings.Company,
                CanModifyCustomDescription = settings.CanModifyCustomDescription,
                CustomDescription = settings.ToCustomDescriptionTextWithEntities()
            };
        }

        userFull.BotInfo = botInfo;

        var botUserDoc = await mongoDatabase.GetCollection<BsonDocument>("eventflow-userreadmodel")
            .Find(Builders<BsonDocument>.Filter.Eq("UserId", botUserId))
            .Project(Builders<BsonDocument>.Projection.Include("BotManagerId"))
            .FirstOrDefaultAsync();
        if (botUserDoc != null &&
            botUserDoc.TryGetValue("BotManagerId", out var managerVal) &&
            !managerVal.IsBsonNull &&
            (managerVal.IsInt64 || managerVal.IsInt32))
        {
            var managerId = managerVal.ToInt64();
            if (managerId > 0 && userFull is MyTelegram.Schema.TUserFull tUserFull)
            {
                tUserFull.BotManagerId = managerId;
            }
        }
    }

    /// <summary>
    /// Resolves bot commands for a private chat between <paramref name="selfUserId"/> and
    /// <paramref name="botUserId"/> by scope specificity (<c>PeerUser</c> &gt; <c>Peer</c> &gt;
    /// <c>Users</c> &gt; <c>Default</c>) and caller language with fallback to <c>""</c>.
    /// </summary>
    private async Task<TVector<IBotCommand>> GetBotCommandsAsync(long botUserId, long selfUserId, List<string> langChain)
    {
        var commands = new TVector<IBotCommand>();

        var scopeNames = new[]
        {
            nameof(TBotCommandScopePeerUser),
            nameof(TBotCommandScopePeer),
            nameof(TBotCommandScopeUsers),
            nameof(TBotCommandScopeDefault)
        };

        var docs = await mongoDatabase.GetCollection<BsonDocument>("bot_commands")
            .Find(Builders<BsonDocument>.Filter.Eq("BotId", botUserId) &
                  Builders<BsonDocument>.Filter.In("ScopeType", scopeNames) &
                  Builders<BsonDocument>.Filter.In("LangCode", langChain))
            .ToListAsync();

        if (docs.Count == 0)
        {
            return commands;
        }

        BsonDocument? selectedDoc = null;
        var candidates = new (string ScopeType, long? PeerId, long? UserId)[]
        {
            (nameof(TBotCommandScopePeerUser), selfUserId, selfUserId),
            (nameof(TBotCommandScopePeer), selfUserId, null),
            (nameof(TBotCommandScopeUsers), null, null),
            (nameof(TBotCommandScopeDefault), null, null)
        };

        foreach (var (scopeType, expectedPeerId, expectedUserId) in candidates)
        {
            foreach (var lang in langChain)
            {
                var match = docs.FirstOrDefault(d =>
                    string.Equals(d.GetValue("ScopeType", BsonString.Empty).AsString, scopeType, StringComparison.Ordinal) &&
                    string.Equals(d.GetValue("LangCode", BsonString.Empty).AsString, lang, StringComparison.OrdinalIgnoreCase) &&
                    MatchesNullableInt64(d, "PeerId", expectedPeerId) &&
                    MatchesNullableInt64(d, "UserId", expectedUserId));

                if (match != null)
                {
                    selectedDoc = match;
                    break;
                }
            }

            if (selectedDoc != null)
            {
                break;
            }
        }

        if (selectedDoc == null || !selectedDoc.TryGetValue("Commands", out var value) || !value.IsBsonArray)
        {
            return commands;
        }

        foreach (var command in value.AsBsonArray.Where(p => p.IsBsonDocument).Select(p => p.AsBsonDocument))
        {
            commands.Add(new TBotCommand
            {
                Command = command.GetValue("Command", string.Empty).AsString,
                Description = command.GetValue("Description", string.Empty).AsString
            });
        }

        return commands;
    }

    private static bool MatchesNullableInt64(BsonDocument doc, string field, long? expected)
    {
        if (!doc.TryGetValue(field, out var val) || val.IsBsonNull)
        {
            return !expected.HasValue;
        }

        if (!expected.HasValue)
        {
            return false;
        }

        return val.BsonType switch
        {
            BsonType.Int64 => val.AsInt64 == expected.Value,
            BsonType.Int32 => val.AsInt32 == expected.Value,
            _ => false
        };
    }

    /// <summary>
    /// Resolves the menu button set by <c>bots.setBotMenuButton</c>: per-user override first,
    /// falling back to the bot-wide default (<c>UserId == null</c>).
    /// </summary>
    private async Task<IBotMenuButton> GetBotMenuButtonAsync(long botUserId, long selfUserId)
    {
        var docs = await mongoDatabase.GetCollection<BsonDocument>("bot_menu_buttons")
            .Find(Builders<BsonDocument>.Filter.Eq("BotId", botUserId) &
                  Builders<BsonDocument>.Filter.Or(
                      Builders<BsonDocument>.Filter.Eq("UserId", selfUserId),
                      Builders<BsonDocument>.Filter.Eq("UserId", BsonNull.Value)))
            .ToListAsync();

        var doc = docs.FirstOrDefault(d => MatchesNullableInt64(d, "UserId", selfUserId))
                  ?? docs.FirstOrDefault(d => MatchesNullableInt64(d, "UserId", null));

        if (doc == null || !doc.TryGetValue("Button", out var value) || !value.IsBsonDocument)
        {
            return new TBotMenuButtonDefault();
        }

        var button = value.AsBsonDocument;

        return button.GetValue("Type", string.Empty).AsString switch
        {
            nameof(TBotMenuButton) => new TBotMenuButton
            {
                Text = button.GetValue("Text", string.Empty).AsString,
                Url = button.GetValue("Url", string.Empty).AsString
            },
            nameof(TBotMenuButtonCommands) => new TBotMenuButtonCommands(),
            _ => new TBotMenuButtonDefault()
        };
    }

    private async Task SetSavedMusicAsync(long targetUserId, IUserFull userFull, long selfUserId)
    {
        try
        {
            // privacyKeySavedMusic: leave userFull.saved_music unset for disallowed viewers,
            // otherwise the pinned song leaks through the profile even though users.getSavedMusic
            // would refuse to list it.
            if (targetUserId != selfUserId)
            {
                var allowed = true;
                await privacyAppService.ApplyPrivacyAsync(selfUserId, targetUserId,
                    _ => allowed = false,
                    [PrivacyType.SavedMusic]);

                if (!allowed)
                {
                    return;
                }
            }

            userFull.SavedMusic = await savedMusicService.GetFirstAsync(targetUserId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load saved music for user {UserId}", targetUserId);
        }
    }

    private async Task SetChatThemeAsync(long selfUserId, long targetUserId, IUserFull userFull)
    {
        try
        {
            var theme = await chatThemeService.GetUserChatThemeAsync(selfUserId, targetUserId);
            if (theme != null)
            {
                userFull.Theme = theme;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load chat theme for user {SelfUserId} -> {TargetUserId}", selfUserId, targetUserId);
        }
    }

    private async Task SetStarRefProgramAsync(long targetUserId, IUserFull userFull)
    {
        try
        {
            // Check if target user is a bot with active affiliate program
            var programsCol = mongoDatabase.GetCollection<BsonDocument>("star_ref_programs");
            var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var filter = Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("bot_id", targetUserId),
                Builders<BsonDocument>.Filter.Or(
                    Builders<BsonDocument>.Filter.Not(Builders<BsonDocument>.Filter.Exists("end_date")),
                    Builders<BsonDocument>.Filter.Eq("end_date", BsonNull.Value),
                    Builders<BsonDocument>.Filter.Gt("end_date", now)
                )
            );

            var program = await programsCol.Find(filter).FirstOrDefaultAsync();
            if (program != null)
            {
                var programMap = new Dictionary<long, BsonDocument> { [targetUserId] = program };
                var revenueMap = await MyTelegram.Messenger.Services.Payments.StarRefAffiliateHelper
                    .ComputeDailyRevenuePerUserAsync(mongoDatabase, [targetUserId], programMap);
                var (wholeStars, nanos) = revenueMap.GetValueOrDefault(targetUserId);
                var durationMonths = (int)MyTelegram.Messenger.Services.Payments.StarRefAffiliateHelper.ReadInt64(program, "duration_months");
                var endDate = (int)MyTelegram.Messenger.Services.Payments.StarRefAffiliateHelper.ReadInt64(program, "end_date");

                userFull.StarrefProgram = new TStarRefProgram
                {
                    BotId = targetUserId,
                    CommissionPermille = (int)MyTelegram.Messenger.Services.Payments.StarRefAffiliateHelper.ReadInt64(program, "commission_permille"),
                    DurationMonths = durationMonths > 0 ? durationMonths : null,
                    EndDate = endDate > now ? endDate : null,
                    DailyRevenuePerUser = new TStarsAmount
                    {
                        Amount = wholeStars,
                        Nanos = nanos
                    }
                };
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load star ref program for bot {BotId}", targetUserId);
        }
    }

    private async Task SetBotCanManageEmojiStatusAsync(long selfUserId, long targetBotId, IUserReadModel targetUser, IUserFull userFull)
    {
        if (!targetUser.Bot)
            return;

        try
        {
            var permissionCol = mongoDatabase.GetCollection<BsonDocument>("bot_emoji_status_permissions");
            var filter = Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("BotId", targetBotId),
                Builders<BsonDocument>.Filter.Eq("UserId", selfUserId)
            );
            var permissionDoc = await permissionCol.Find(filter).FirstOrDefaultAsync();
            if (permissionDoc != null && permissionDoc.Contains("Enabled") && permissionDoc["Enabled"].AsBoolean)
            {
                userFull.BotCanManageEmojiStatus = true;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to check bot emoji status permission for bot {BotId} user {UserId}", targetBotId, selfUserId);
        }
    }

    private async Task SetPinnedMsgIdAsync(long selfUserId, long targetUserId, IUserFull userFull)
    {
        var pinnedMsgId = await pinnedMessageResolver.GetPrivateChatPinnedMsgIdAsync(selfUserId, targetUserId);
        if (pinnedMsgId.HasValue)
        {
            userFull.PinnedMsgId = pinnedMsgId.Value;
        }
    }

    /// <summary>
    /// The wallpaper the caller set for this chat with <c>messages.setChatWallPaper</c>, or the one
    /// the other side set for both. Without it the wallpaper is stored but never reported, and the
    /// client falls back to the default one on every fresh start.
    /// See https://corefork.telegram.org/api/wallpapers
    /// </summary>
    private async Task SetWallPaperAsync(long selfUserId, long targetUserId, IUserFull userFull)
    {
        var (wallPaper, overridden) = await chatWallPaperService.GetChatWallPaperAsync(selfUserId,
            new Peer(PeerType.User, targetUserId));
        if (wallPaper == null)
        {
            return;
        }

        userFull.Wallpaper = wallPaper;
        userFull.WallpaperOverridden = overridden;
    }

    private async Task SetNoForwardsAsync(long selfUserId, long targetUserId, IUserReadModel userReadModel, IUserFull userFull)
    {
        if (selfUserId == targetUserId ||
            PeerKindHelper.IsBotOrSystem(userReadModel) ||
            peerHelper.IsBotUser(targetUserId) ||
            MyTelegramConsts.IsReservedSystemBotUserId(targetUserId) ||
            userReadModel.Support ||
            userReadModel.IsDeleted == true)
        {
            return;
        }

        var state = await privateChatNoForwardsService.GetStateAsync(selfUserId, targetUserId);
        userFull.NoforwardsMyEnabled = state.Enabled && state.EnabledByUserId == selfUserId;
        userFull.NoforwardsPeerEnabled = state.Enabled && state.EnabledByUserId == targetUserId;
    }
}
