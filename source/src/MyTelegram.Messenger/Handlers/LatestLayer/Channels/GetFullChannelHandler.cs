using MyTelegram.Services.Services;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Phone;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Services.Stickers;
using MyTelegram.Messenger.Services.Stories;
using MyTelegram.Messenger.Services.Themes;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;
/// <summary>
/// Get full info about a <a href="https://corefork.telegram.org/api/channel#supergroups">supergroup</a>, <a href="https://corefork.telegram.org/api/channel#gigagroups">gigagroup</a> or <a href="https://corefork.telegram.org/api/channel#channels">channel</a>
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 406 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 403 CHANNEL_PUBLIC_GROUP_NA channel/supergroup not available.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.getFullChannel"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class GetFullChannelHandler(
    IMessageAppService messageAppService,
    IAccessHashHelper2 accessHashHelper2,
    IQueryProcessor queryProcessor,
    IUserConverterService userConverterService,
    IChatConverterService chatConverterService,
    IPhotoAppService photoAppService,
    ILogger<GetFullChannelHandler> logger,
    IChannelAppService channelAppService,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IStoryResponseBuilder storyResponseBuilder,
    IMongoDatabase mongoDatabase,
    IBotVerificationStore botVerificationStore,
    IPinnedMessageResolver pinnedMessageResolver,
    IChatWallPaperService chatWallPaperService,
    IChatThemeService chatThemeService,
    IPeerTranslationSettingsStore peerTranslationSettings,
    IFileReferenceHelper fileReferenceHelper,
    IBoostService boostService,
    IBoostLevelCalculator boostLevelCalculator,
    IChannelBoostLevelCache channelBoostLevelCache,
    IStickerSetStore stickerSetStore,
    IStickerSetMapper stickerSetMapper,
    IInstalledStickerSetStore installedStickerSetStore,
    ISlowModeTracker slowModeTracker,
    IChannelInputResolver channelInputResolver,
    EphemeralService ephemeral, GroupBotCommands groupBotCommands, Services.Communities.CommunityService communities) : RpcResultObjectHandler<RequestGetFullChannel, MyTelegram.Schema.Messages.IChatFull>
{
    protected override async Task<MyTelegram.Schema.Messages.IChatFull> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Channels.RequestGetFullChannel obj)
    {
        if (await communities.FullAsync(input, obj.Channel) is { } community) return community;
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        var channelReadModel = await channelAppService.GetAsync((long?)channelId);
        channelReadModel.ThrowExceptionIfChannelDeleted();

            var channelFullReadModel = await channelAppService.GetChannelFullAsync(channelId);
            if (channelFullReadModel == null)
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }

            // Peeking clients render the chat header from the full channel, so the peek window
            // granted by messages.checkChatInvite has to be honoured here too.
            if (await channelAppService.SendRpcErrorIfNoReadAccessAsync(input, channelReadModel!))
            {
                return null !;
            }

            var dialogReadModel = await queryProcessor.ProcessAsync(new GetDialogByIdQuery(DialogId.Create(input.UserId, PeerType.Channel, channelId).Value));
            if (dialogReadModel == null)
            {
                logger.LogDebug("Dialog not exists, userId: {UserId}, toPeer: {ToPeer}", input.UserId, new Peer(PeerType.Channel, channelId));
            }
            else
            {
                channelFullReadModel!.ReadInboxMaxId = dialogReadModel.ReadInboxMaxId;
                channelFullReadModel.ReadOutboxMaxId = dialogReadModel.ReadOutboxMaxId;
                var maxId = new[]
                {
                    dialogReadModel.ReadInboxMaxId,
                    dialogReadModel.ReadOutboxMaxId,
                    dialogReadModel.ChannelHistoryMinId
                }.Max();
                channelFullReadModel.UnreadCount = channelReadModel!.TopMessageId - maxId;
            }

            var channelMemberReadModel = await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(channelId, input.UserId));
            var peerNotifySettings = await queryProcessor.ProcessAsync(new GetPeerNotifySettingsByIdQuery(PeerNotifySettingsId.Create(input.UserId, PeerType.Channel, channelId).Value));
            var photoReadModel = await photoAppService.GetAsync(channelReadModel!.PhotoId);
            IChatInviteReadModel? chatInviteReadModel = null;
            if (channelReadModel.AdminList.Any(p => p.UserId == input.UserId))
            {
                chatInviteReadModel = await queryProcessor.ProcessAsync(new GetPermanentChatInviteQuery(channelId, input.UserId));
            }

            await channelBoostLevelCache.EnsureFreshAsync();
            var chatFull = chatConverterService.ToChannelFull(input, channelReadModel, photoReadModel, channelFullReadModel!, channelMemberReadModel, peerNotifySettings, chatInviteReadModel);
            await SetActiveGroupCallAsync(input, channelId, chatFull);
            var fullChat = chatFull.FullChat;
            if (fullChat is TChannelFull layeredChannelFull)
            {
                layeredChannelFull.HasWelcomeMessages = await ephemeral.HasWelcomeAsync(channelId);
                // ChannelReadModel.Pts only advances on SetChannelPtsEvent (new posts), whereas
                // edits, deletes, pins, reply updates, and fact-checks advance PtsReadModel via UpdatePtsCommand.
                var channelPts = await queryProcessor.ProcessAsync(new GetPtsByPeerIdQuery(channelId));
                if (channelPts != null && channelPts.Pts > layeredChannelFull.Pts)
                {
                    layeredChannelFull.Pts = channelPts.Pts;
                }

                var sendAs = await messageAppService.GetDefaultSendAsAsync(input.UserId, channelId.ToChannelPeer());
                layeredChannelFull.DefaultSendAs = sendAs?.ToPeer();
                if (sendAs is { PeerType: PeerType.Channel } && sendAs.PeerId != channelId &&
                    sendAs.PeerId != channelReadModel.LinkedChatId)
                {
                    chatFull.Chats.Add(await chatConverterService.GetChannelAsync(input, sendAs.PeerId, true, null));
                }

                layeredChannelFull.ViewForumAsMessages = dialogReadModel?.ViewForumAsMessages ?? false;
                layeredChannelFull.ParticipantsHidden = channelReadModel.ParticipantsHidden;
                if (channelMemberReadModel == null || channelMemberReadModel.Left || channelMemberReadModel.Kicked)
                {
                    layeredChannelFull.CanViewParticipants = false;
                }

                // Set pending requests for channel admin
                layeredChannelFull.GuardBotId = channelReadModel.GuardBotId;
                await SetRecentRequestersAsync(input, layeredChannelFull, chatFull);
                await groupBotCommands.ApplyAsync(input, channelReadModel, channelMemberReadModel, chatFull);
                await SetStarGiftsCountAsync(channelId, layeredChannelFull);
                await SetBoostsInfoAsync(input, channelReadModel, layeredChannelFull, chatFull);
                await SetBotVerificationAsync(channelId, layeredChannelFull, chatFull);
                await SetPinnedMsgIdAsync(channelId, layeredChannelFull);
                foreach (var channel in chatFull.Chats.OfType<TChannel>().Where(c => c.Id == channelId))
                    channel.PinnedMsgId = layeredChannelFull.PinnedMsgId;
                await SetStoriesAsync(input, channelId, layeredChannelFull);
                await SetWallPaperAsync(channelId, layeredChannelFull);
                await SetChatThemeAsync(channelId, layeredChannelFull);
            }

            // channelFull.translations_disabled: whether this caller dismissed the translation popup
            // for this channel. Per account, per peer, so it cannot come from the mapper — which used
            // to hardcode it to false. See https://corefork.telegram.org/api/translation
            if (fullChat is TChannelFull translatable)
            {
                translatable.ShareTheme = await ShareThemeStore.ReadAsync(mongoDatabase, channelId, true);
                translatable.TranslationsDisabled = await peerTranslationSettings.IsDisabledAsync(
                    input.UserId, new Peer(PeerType.Channel, channelId));
                if (channelReadModel.GeoPoint is { } geoPoint)
                {
                    translatable.Location = new TChannelLocation
                    {
                        GeoPoint = new TGeoPoint
                        {
                            Lat = geoPoint.Lat,
                            Long = geoPoint.Long,
                            AccuracyRadius = geoPoint.AccuracyRadius
                        },
                        Address = channelReadModel.Address ?? string.Empty
                    };
                }
            }

            IChat? linkedChannel = null;
            if (channelFullReadModel!.LinkedChatId.HasValue)
            {
                var linkedChannelReadModel = await channelAppService.GetAsync((long?)channelFullReadModel.LinkedChatId.Value);
                if (linkedChannelReadModel is { IsDeleted: false })
                {
                    var linkedChannelPhotoReadModel = await photoAppService.GetAsync(linkedChannelReadModel.PhotoId);
                    var linkedChannelMemberReadModel = await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(linkedChannelReadModel.ChannelId, input.UserId));
                    linkedChannel = chatConverterService.ToChannel(input, linkedChannelReadModel, linkedChannelPhotoReadModel, linkedChannelMemberReadModel, linkedChannelMemberReadModel == null || linkedChannelMemberReadModel.Left);
                //r.Chats.Add(linkedChannel);
                }
                else if (fullChat is TChannelFull full)
                {
                    full.LinkedChatId = null;
                }
            }

            if (linkedChannel != null)
            {
                chatFull.Chats.Add(linkedChannel);
            }

            // Add monoforum to chats so client can cache it
            if (channelReadModel!.LinkedMonoforumId.HasValue)
            {
                var monoforumReadModel = await channelAppService.GetAsync((long?)channelReadModel.LinkedMonoforumId.Value);
                if (monoforumReadModel is { IsDeleted: false })
                {
                    var monoforumPhotoReadModel = await photoAppService.GetAsync(monoforumReadModel.PhotoId);
                    var monoforumMemberReadModel = await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(monoforumReadModel.ChannelId, input.UserId));
                    var monoforumChat = chatConverterService.ToChannel(input, monoforumReadModel, monoforumPhotoReadModel, monoforumMemberReadModel, monoforumMemberReadModel == null || monoforumMemberReadModel.Left);
                    chatFull.Chats.Add(monoforumChat);
                }
            }

            await communities.DecorateFullChannelAsync(input, chatFull);
            await MyTelegram.Messenger.Converters.ConverterServices.ChatConverterService.ApplyNewsAsync(
                mongoDatabase, input.UserId, chatFull.Chats);
            return chatFull;
    }

    private async Task SetActiveGroupCallAsync(
        IRequestInput input,
        long channelId,
        MyTelegram.Schema.Messages.IChatFull chatFull)
    {
        var activeCall = await GroupCallStateHelper.FindActivePeerCallAsync(
            mongoDatabase,
            channelId,
            PeerType.Channel);
        if (activeCall != null)
        {
            GroupCallStateHelper.ApplyActiveCallToChatFull(chatFull, activeCall, input.UserId,
                    await GroupCallStateHelper.GetSavedDefaultJoinAsAsync(mongoDatabase, input.UserId, (PeerType)activeCall.PeerType, activeCall.PeerId));
        }
    }

    /// <summary>
    /// Attaches the channel's active <a href="https://corefork.telegram.org/api/stories">stories</a> and
    /// flags whether it has any pinned on the profile, so the channel profile can render its story section.
    /// </summary>
    private async Task SetStoriesAsync(IRequestInput input, long channelId, TChannelFull channelFull)
    {
        if (channelFull is not TChannelFull tFull)
        {
            return;
        }

        var storyCollection = mongoDatabase.GetCollection<StoryDocument>("stories");
        var currentTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var activeFilter = Builders<StoryDocument>.Filter.And(
            Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerId, channelId),
            Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerType, StoryHelper.PeerTypeChannel),
            Builders<StoryDocument>.Filter.Eq(s => s.Deleted, false),
            Builders<StoryDocument>.Filter.Lte(s => s.Date, currentTime),
            Builders<StoryDocument>.Filter.Gte(s => s.ExpireDate, currentTime));

        var stories = await storyCollection.Find(activeFilter).SortBy(s => s.StoryId).ToListAsync();

        var pinnedCount = await storyCollection.CountDocumentsAsync(
            Builders<StoryDocument>.Filter.And(
                Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerId, channelId),
                Builders<StoryDocument>.Filter.Eq(s => s.OwnerPeerType, StoryHelper.PeerTypeChannel),
                Builders<StoryDocument>.Filter.Eq(s => s.Pinned, true),
                Builders<StoryDocument>.Filter.Eq(s => s.Deleted, false)));

        tFull.StoriesPinnedAvailable = pinnedCount > 0;

        if (stories.Count == 0)
        {
            return;
        }

        var sentReactions = await storyResponseBuilder.GetSentReactionsAsync(
            channelId, StoryHelper.PeerTypeChannel, stories.Select(s => s.StoryId), input.UserId);

        var storyItems = new TVector<IStoryItem>();
        foreach (var story in stories)
        {
            sentReactions.TryGetValue(story.StoryId, out var sentReaction);
            storyItems.Add(StoryHelper.ConvertToStoryItem(fileReferenceHelper, story, input.UserId, sentReaction));
        }

        var maxReadId = await GetChannelMaxReadIdAsync(input.UserId, channelId);

        tFull.Stories = new TPeerStories
        {
            Peer = new TPeerChannel { ChannelId = channelId },
            Stories = storyItems,
            MaxReadId = maxReadId > 0 ? maxReadId : null
        };
    }

    private async Task<int> GetChannelMaxReadIdAsync(long userId, long channelId)
    {
        var readDoc = await mongoDatabase.GetCollection<MongoDB.Bson.BsonDocument>("story_reads")
            .Find(Builders<MongoDB.Bson.BsonDocument>.Filter.And(
                Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("userId", userId),
                Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("ownerPeerId", channelId),
                Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("ownerPeerType", StoryHelper.PeerTypeChannel)))
            .FirstOrDefaultAsync();

        return readDoc != null && readDoc.Contains("maxReadId") ? readDoc["maxReadId"].AsInt32 : 0;
    }

    private async Task SetStarGiftsCountAsync(long channelId, TChannelFull channelFull)
    {
        var col = mongoDatabase.GetCollection<SavedStarGiftDocument>("saved-star-gifts");
        var count = (int)await col.CountDocumentsAsync(
            Builders<SavedStarGiftDocument>.Filter.And(
                Builders<SavedStarGiftDocument>.Filter.Eq(d => d.OwnerChannelId, channelId),
                Builders<SavedStarGiftDocument>.Filter.Eq(d => d.Saved, true)
            ));
        if (count > 0) channelFull.StargiftsCount = count;
    }

    /// <summary>
    /// The channel wallpaper set with <c>messages.setChatWallPaper</c>. It belongs to the channel, so
    /// every member sees the same one.
    /// See https://corefork.telegram.org/api/wallpapers
    /// </summary>
    private async Task SetWallPaperAsync(long channelId, TChannelFull channelFull)
    {
        if (channelFull is not TChannelFull tChannelFull)
        {
            return;
        }

        var (wallPaper, _) = await chatWallPaperService.GetChatWallPaperAsync(channelId,
            new Peer(PeerType.Channel, channelId));

        if (wallPaper != null)
        {
            tChannelFull.Wallpaper = wallPaper;
        }
    }

    private async Task SetChatThemeAsync(long channelId, TChannelFull channelFull)
    {
        if (channelFull is not TChannelFull tChannelFull)
        {
            return;
        }

        var emoticon = await chatThemeService.GetChannelThemeEmoticonAsync(channelId);
        if (!string.IsNullOrEmpty(emoticon))
        {
            tChannelFull.ThemeEmoticon = emoticon;
        }
    }

    private async Task SetRecentRequestersAsync(IRequestInput input, TChannelFull layeredChannelFull, MyTelegram.Schema.Messages.IChatFull chatFull)
    {
        var channelId = layeredChannelFull.Id;
        if (await channelAdminRightsChecker.HasChatAdminRightAsync(channelId, input.UserId, p => p.InviteUsers))
        {
            var pendingRequestsCount = await queryProcessor.ProcessAsync(new GetPendingRequestsCountQuery(channelId));
            if (pendingRequestsCount > 0)
            {
                layeredChannelFull.RequestsPending = pendingRequestsCount;
                var recentRequesters = await queryProcessor.ProcessAsync(new GetRecentRequestUserIdListQuery(channelId, 5));
                layeredChannelFull.RecentRequesters = [..recentRequesters];
                var users = await userConverterService.GetUserListAsync(input, [..recentRequesters], false, false);
                chatFull.Users = [..users];
            }
        }
    }

    /// <summary>
    /// The <a href="https://corefork.telegram.org/api/bots/verification">third-party verification</a>
    /// badge: the full description on <c>channelFull</c>, the bare icon on the <c>channel</c> that
    /// travels with it.
    /// </summary>
    private async Task SetBotVerificationAsync(long channelId, TChannelFull channelFull, MyTelegram.Schema.Messages.IChatFull chatFull)
    {
        var doc = await botVerificationStore.GetForChannelAsync(channelId);
        if (doc == null || doc.Icon == 0)
        {
            return;
        }

        var bv = doc.ToBotVerification();
        if (channelFull is TChannelFull tFull) tFull.BotVerification = bv;

        var ch = chatFull.Chats?.OfType<TChannel>().FirstOrDefault(c => c.Id == channelId);
        if (ch != null)
        {
            ch.BotVerificationIcon = doc.Icon;
        }
    }

    private async Task SetBoostsInfoAsync(
        IRequestInput input,
        IChannelReadModel channelReadModel,
        TChannelFull channelFull,
        MyTelegram.Schema.Messages.IChatFull chatFull)
    {
        if (channelFull is not TChannelFull tFull)
        {
            return;
        }

        var channelId = channelReadModel.ChannelId;

        // Live channel boost level on the embedded TChannel
        var liveLevel = await boostLevelCalculator.GetLevelAsync(channelId);
        channelBoostLevelCache.SetLevel(channelId, liveLevel);
        var ch = chatFull.Chats?.OfType<TChannel>().FirstOrDefault(c => c.Id == channelId);
        if (ch != null)
        {
            ch.Level = liveLevel > 0 ? liveLevel : null;
        }

        // Active boosts applied by the requesting user to this channel/supergroup
        var userBoosts = await boostService.GetUserActiveBoostCountAsync(channelId, input.UserId);
        tFull.BoostsApplied = userBoosts > 0 ? userBoosts : null;

        // Read legacy fields if the channel read model hasn't replayed the new EventFlow events yet
        MongoDB.Bson.BsonDocument? channelDoc = null;
        var needLegacyDoc =
            (!channelReadModel.Broadcast && !channelReadModel.IsMonoforum && (channelReadModel.BoostsToUnblockRestrictions <= 0 || !channelReadModel.EmojiStickerSetId.HasValue))
            || !tFull.SendPaidMessagesStars.HasValue;

        if (needLegacyDoc)
        {
            var channelCol = mongoDatabase.GetCollection<MongoDB.Bson.BsonDocument>("eventflow-channelreadmodel");
            channelDoc = await channelCol.Find(
                Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("ChannelId", channelId)
            ).FirstOrDefaultAsync();
        }

        // RestrictedSponsored (flags2.11): broadcast channel owner only
        if (channelReadModel.Broadcast && !channelReadModel.IsMonoforum && channelReadModel.CreatorId == input.UserId)
        {
            tFull.RestrictedSponsored = channelReadModel.RestrictedSponsored;
        }
        else
        {
            tFull.RestrictedSponsored = false;
        }

        // BoostsUnrestrict (flags2.9) and EmojiSet (flags.15): supergroups only
        if (!channelReadModel.Broadcast && !channelReadModel.IsMonoforum)
        {
            var boostsUnrestrict = channelReadModel.BoostsToUnblockRestrictions;
            if (boostsUnrestrict <= 0 && channelDoc != null
                && channelDoc.Contains("BoostsToUnblockRestrictions")
                && !channelDoc["BoostsToUnblockRestrictions"].IsBsonNull)
            {
                boostsUnrestrict = BoostDocumentReader.GetInt32(channelDoc, "BoostsToUnblockRestrictions");
            }
            tFull.BoostsUnrestrict = boostsUnrestrict > 0 ? boostsUnrestrict : null;

            long? emojiSetId = channelReadModel.EmojiStickerSetId;
            if (!emojiSetId.HasValue && channelDoc != null
                && channelDoc.Contains("EmojiSet")
                && !channelDoc["EmojiSet"].IsBsonNull)
            {
                var legacyId = BoostDocumentReader.GetInt64(channelDoc, "EmojiSet");
                if (legacyId > 0)
                {
                    emojiSetId = legacyId;
                }
            }

            if (emojiSetId.HasValue && emojiSetId.Value > 0)
            {
                var stickerSetDoc = await stickerSetStore.FindByIdAsync(emojiSetId.Value);
                if (stickerSetDoc != null)
                {
                    var overlay = await installedStickerSetStore.GetOverlayAsync(input.UserId, [emojiSetId.Value]);
                    overlay.TryGetValue(emojiSetId.Value, out var installed);
                    tFull.Emojiset = stickerSetMapper.BuildHeader(input, stickerSetDoc, installed);
                }
            }

            tFull.CanSetStickers = true;
            var groupStickerSetId = channelReadModel.StickerSetId;
            if (groupStickerSetId is > 0)
            {
                var groupStickerSetDoc = await stickerSetStore.FindByIdAsync(groupStickerSetId.Value);
                if (groupStickerSetDoc != null)
                {
                    var overlay = await installedStickerSetStore.GetOverlayAsync(input.UserId, [groupStickerSetId.Value]);
                    overlay.TryGetValue(groupStickerSetId.Value, out var installed);
                    tFull.Stickerset = stickerSetMapper.BuildHeader(input, groupStickerSetDoc, installed);
                }
            }
            else
            {
                tFull.Stickerset = null;
            }
        }
        else
        {
            tFull.BoostsUnrestrict = null;
            tFull.Emojiset = null;
            tFull.CanSetStickers = false;
            tFull.Stickerset = null;
        }

        // Per-user slowmode countdown (suppressed for creator, admins, and boosters meeting boosts_unrestrict)
        if (tFull.SlowmodeSeconds is > 0 && !channelReadModel.Broadcast && !channelReadModel.IsMonoforum)
        {
            var isPrivileged = channelReadModel.CreatorId == input.UserId
                || channelReadModel.AdminList.Any(a => a.UserId == input.UserId);
            if (!isPrivileged && !await boostService.HasUnrestrictBoostsAsync(channelReadModel, input.UserId))
            {
                var lastSendDate = await slowModeTracker.GetLastSendDateAsync(channelId, input.UserId);
                var nextSendDate = lastSendDate > 0 ? lastSendDate + tFull.SlowmodeSeconds.Value : 0;
                tFull.SlowmodeNextSendDate = nextSendDate > CurrentDate ? nextSendDate : null;
            }
            else
            {
                tFull.SlowmodeNextSendDate = null;
            }
        }
        else
        {
            tFull.SlowmodeNextSendDate = null;
        }

        // SendPaidMessagesStars (paid messages price)
        if (!tFull.SendPaidMessagesStars.HasValue && channelDoc != null
            && channelDoc.Contains("SendPaidMessagesStars")
            && !channelDoc["SendPaidMessagesStars"].IsBsonNull)
        {
            tFull.SendPaidMessagesStars = BoostDocumentReader.GetInt64(channelDoc, "SendPaidMessagesStars");
        }
    }

    private async Task SetPinnedMsgIdAsync(long channelId, TChannelFull channelFull)
    {
        var pinnedMsgId = await pinnedMessageResolver.GetChannelPinnedMsgIdAsync(channelId);
        if (pinnedMsgId.HasValue && channelFull is TChannelFull tChannelFull)
        {
            tChannelFull.PinnedMsgId = pinnedMsgId.Value;
        }
    }
}
