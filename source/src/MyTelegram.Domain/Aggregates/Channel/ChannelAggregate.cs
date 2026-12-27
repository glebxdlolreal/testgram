namespace MyTelegram.Domain.Aggregates.Channel;

[EnableAutoGeneration]
public class ChannelAggregate : MyInMemorySnapshotAggregateRoot<ChannelAggregate, ChannelId, ChannelSnapshot>
{
    private static readonly int[] AllowedSlowModeSeconds = [0, 10, 30, 60, 300, 900, 3600];
    private readonly ChannelState _state = new();

    public ChannelAggregate(ChannelId id) : base(id,
        SnapshotEveryFewVersionsStrategy.Default)
    {
        Register(_state);
    }

    public void RemoveChannelAdmin(long adminUserId)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        var channelId = _state.ChannelId;
        var adminList = _state.ChatAdmins.Values.Where(p => p.UserId != adminUserId).ToList();

        Emit(new ChannelAdminRemovedEvent(channelId, adminUserId, adminList));
    }

    public void UpdateChannelTopMessageId(int topMessageId)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new ChannelTopMessageIdUpdatedEvent(_state.ChannelId, topMessageId));
    }

    public void ToggleJoinRequest(RequestInfo requestInfo, bool enabled, long? guardBotId, bool applyToInvites)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        CheckAdminRights(requestInfo, r => r.ChangeInfo);
        Emit(new ChannelJoinRequestUpdatedEvent(requestInfo, _state.ChannelId, enabled, guardBotId, applyToInvites));
    }
    public void ToggleParticipantsHidden(RequestInfo requestInfo, bool enabled)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        CheckAdminRights(requestInfo, r => r.ChangeInfo);
        Emit(new ChannelParticipantsHiddenUpdatedEvent(requestInfo, _state.ChannelId, enabled));
    }

    /// <summary>
    /// Turns autotranslation of every post on or off for all users of a channel, which is what the
    /// <c>channel.autotranslation</c> flag reports. The boost level the feature needs
    /// (<c>channel_autotranslation_level_min</c>) is checked by the handler, because the aggregate holds
    /// no boosts; the right is <c>change_info</c>, like every sibling toggle, because clients put the
    /// switch on the channel edit screen rather than behind ownership.
    /// See https://corefork.telegram.org/api/translation#autotranslation-for-channels
    /// </summary>
    public void ToggleAutotranslation(RequestInfo requestInfo, bool enabled)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        CheckAdminRights(requestInfo, r => r.ChangeInfo);
        Emit(new ChannelAutotranslationUpdatedEvent(requestInfo, _state.ChannelId, enabled));
    }

    /// <summary>
    /// Records the channel/supergroup's computed boost level so <c>channel.level</c> stays current
    /// across all sessions and read-model caches.
    /// See https://corefork.telegram.org/api/boost
    /// </summary>
    public void UpdateBoostLevel(int level)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new ChannelBoostLevelUpdatedEvent(_state.ChannelId, level));
    }

    /// <summary>
    /// Configures how many boosts a member must assign to a supergroup to bypass slow mode and
    /// default chat restrictions (1-8, or 0 to disable). Requires <c>ban_users</c> admin right.
    /// See https://corefork.telegram.org/api/boost#bypass-slowmode-and-chat-restrictions
    /// </summary>
    public void SetBoostsToUnblockRestrictions(RequestInfo requestInfo, int boosts)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        CheckAdminRights(requestInfo, r => r.BanUsers);
        Emit(new ChannelBoostsToUnblockRestrictionsUpdatedEvent(requestInfo, _state.ChannelId, boosts));
    }

    /// <summary>
    /// Associates (or clears) a custom emoji stickerset for a supergroup.
    /// See https://corefork.telegram.org/api/boost#setting-a-custom-emoji-stickerset-for-supergroups
    /// </summary>
    public void SetEmojiStickers(RequestInfo requestInfo, long? stickerSetId)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        CheckAdminRights(requestInfo, r => r.ChangeInfo);
        Emit(new ChannelEmojiStickersUpdatedEvent(requestInfo, _state.ChannelId, stickerSetId));
    }

    /// <summary>
    /// Enables or disables sponsored messages (ads) on a broadcast channel (owner only).
    /// See https://corefork.telegram.org/api/boost#disable-ads-on-the-channel
    /// </summary>
    public void RestrictSponsoredMessages(RequestInfo requestInfo, bool restricted)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        if (_state.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        if (_state.CreatorId != requestInfo.UserId)
        {
            RpcErrors.RpcErrors400.ChatAdminRequired.ThrowRpcError();
        }

        if (_state.RestrictedSponsored == restricted)
        {
            RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
        }

        Emit(new ChannelSponsoredMessagesRestrictedEvent(requestInfo, _state.ChannelId, restricted));
    }

    /// <summary>
    /// Updates the geolocation and address of a geogroup supergroup.
    /// See https://corefork.telegram.org/method/channels.editLocation
    /// </summary>
    public void EditLocation(RequestInfo requestInfo, GeoPoint? geoPoint, string? address)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        if (_state.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        }

        if (_state.Broadcast)
        {
            RpcErrors.RpcErrors400.MegagroupRequired.ThrowRpcError();
        }

        CheckAdminRights(requestInfo, r => r.ChangeInfo);
        Emit(new ChannelLocationEditedEvent(requestInfo, _state.ChannelId, geoPoint, address));
    }

    /// <summary>
    /// Sets the main profile tab for this channel or supergroup.
    /// See https://corefork.telegram.org/method/channels.setMainProfileTab
    /// </summary>
    public void SetMainProfileTab(RequestInfo requestInfo, string? mainProfileTab)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        if (_state.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        }

        CheckAdminRights(requestInfo, r => r.ChangeInfo);

        if (string.Equals(_state.MainProfileTab, mainProfileTab, StringComparison.Ordinal))
        {
            RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
        }

        Emit(new ChannelMainProfileTabUpdatedEvent(requestInfo, _state.ChannelId, mainProfileTab));
    }


    /// <summary>
    /// Sets the reactions that are allowed in this channel/supergroup.
    /// See https://corefork.telegram.org/method/messages.setChatAvailableReactions
    /// </summary>
    public void SetAvailableReactions(RequestInfo requestInfo,
        ReactionType reactionType,
        List<string>? availableReactions,
        bool allowCustom,
        bool paidEnabled,
        int? reactionsLimit = null)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        CheckAdminRights(requestInfo, r => r.ChangeInfo);
        Emit(new ChannelAvailableReactionsChangedEvent(requestInfo, _state.ChannelId, reactionType,
            availableReactions, allowCustom, paidEnabled, reactionsLimit));
    }

    public void UpdateParticipantCount(int updatedCount)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        var newParticipantCount = _state.ParticipantCount + updatedCount;
        Emit(new ChannelParticipantCountChangedEvent(_state.ChannelId, newParticipantCount));
    }

    public void DeleteChannel(RequestInfo requestInfo)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);

        if (_state.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        }

        if (_state.CreatorId != requestInfo.UserId)
        {
            RpcErrors.RpcErrors400.ChatAdminRequired.ThrowRpcError();
        }

        var megagroup = !_state.Broadcast;
        Emit(new ChannelDeletedEvent(requestInfo, _state.ChannelId, _state.Broadcast, megagroup, _state.AccessHash, _state.Title));
    }

    public void CheckChannelState(
        RequestInfo requestInfo,
        long senderPeerId,
        int messageId,
        int date,
        MessageSubType messageSubType)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);

        if (_state.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        var admin = _state.GetAdmin(senderPeerId);
        var isCreator = _state.CreatorId == senderPeerId;
        // Sending as the channel itself is only allowed for (anonymous) admins
        var isAdmin = isCreator || admin != null || senderPeerId == _state.ChannelId;

        if (messageSubType != MessageSubType.InviteToChannel)
        {
            if (_state.Broadcast)
            {
                if (messageSubType != MessageSubType.StarGift &&
                    !isCreator && (admin == null || !admin.AdminRights.PostMessages))
                {
                    RpcErrors.RpcErrors403.ChatWriteForbidden.ThrowRpcError();
                }
            }
            else if (!isAdmin && _state.GetDefaultBannedRights().SendMessages)
            {
                // Admins are not affected by default banned rights
                RpcErrors.RpcErrors403.ChatWriteForbidden.ThrowRpcError();
            }
        }

        // Slow mode is checked per user before sending (see ISlowModeTracker in MessageAppService & ForwardMessagesHandler)

        Emit(new CheckChannelStateCompletedEvent(
            requestInfo,
            senderPeerId,
            messageId,
            date,
            _state.Broadcast,
            _state.Broadcast ? 1 : 0,
            _state.BotUserIdList,
            _state.LinkedChannelId));
    }

    public void CreateChannel(RequestInfo requestInfo,
        long channelId,
        long creatorId,
        bool broadcast,
        bool megaGroup,
        string title,
        string? about,
        GeoPoint? geoPoint,
        string? address,
        long accessHash,
        int date,
        long randomId,
        IMessageAction messageAction,
        int? ttlPeriod,
        bool migratedFromChat,
        long? migratedFromChatId,
        int? migratedMaxId,
        long? photoId,
        bool autoCreateFromChat = false,
        bool ttlFromDefaultSetting = false,
        List<long>? memberUserIds = null,
        List<long>? botUserIds = null,
        bool forum = false,
        bool forumTabs = false,
        List<long>? missingInviteeUserIds = null
        )
    {
        Specs.AggregateIsNew.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new ChannelCreatedEvent(requestInfo,
            channelId,
            creatorId,
            broadcast,
            megaGroup,
            title,
            about,
            geoPoint,
            address,
            accessHash,
            date,
            randomId,
            messageAction,
            ttlPeriod,
            migratedFromChat,
            migratedFromChatId,
            migratedMaxId,
            photoId,
            autoCreateFromChat,
            ttlFromDefaultSetting,
            memberUserIds ?? [],
            botUserIds ?? [],
            forum,
            forumTabs,
            missingInviteeUserIds ?? []
        ));
    }

    public void EditChannelAbout(RequestInfo requestInfo,
        long selfUserId,
        string? about)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        CheckAdminRights(requestInfo, r => r.ChangeInfo);

        if (about?.Length > MyTelegramConsts.ChatAboutMaxLength)
        {
            RpcErrors.RpcErrors400.ChatAboutTooLong.ThrowRpcError();
        }

        Emit(new ChannelAboutEditedEvent(requestInfo, _state.ChannelId, about));
    }

    public void EditChannelAdmin(RequestInfo requestInfo,
        long promotedBy,
        bool canEdit,
        long userId,
        bool isBot,
        bool isChannelMember,
        ChatAdminRights adminRights,
        string rank,
        int date,
        bool shouldCreatePermanentChatInvite
    )
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        CheckAdminRights(requestInfo, r => r.AddAdmins);

        // The rights of the creator can not be changed, the creator can only change his own rank/anonymous flag
        if (userId == _state.CreatorId)
        {
            if (requestInfo.UserId != _state.CreatorId)
            {
                RpcErrors.RpcErrors400.UserCreator.ThrowRpcError();
            }

            var creatorRights = ChatAdminRights.GetCreatorRights();
            creatorRights.Anonymous = adminRights.Anonymous;
            adminRights = creatorRights;
        }

        // flags value==0 means no rights(should remove member from admin list)
        var removeAdminFromList = adminRights.GetFlags().ToInt32() == 0;
        var isNewAdmin = !_state.ChatAdmins.ContainsKey(userId);

        // Only check the admin count limit when adding a new admin
        if (isNewAdmin && !removeAdminFromList && _state.ChatAdmins.Count >= MyTelegramConsts.ChannelAdminMaxCount)
        {
            RpcErrors.RpcErrors400.AdminsTooMuch.ThrowRpcError();
        }

        // A non-creator admin can only edit admins promoted by himself
        if (!isNewAdmin && requestInfo.UserId != _state.CreatorId &&
            _state.GetAdmin(userId)?.PromotedBy != requestInfo.UserId)
        {
            RpcErrors.RpcErrors400.UserAdminInvalid.ThrowRpcError();
        }
        var isBroadcast = _state.Broadcast;

        Emit(new ChannelAdminRightsEditedEvent(requestInfo,
            _state.ChannelId,
            promotedBy,
            canEdit,
            userId,
            isBot,
            isChannelMember,
            isNewAdmin,
            adminRights,
            rank,
            removeAdminFromList,
            date,
            isBroadcast,
            shouldCreatePermanentChatInvite
        ));
    }

    public void EditChannelDefaultBannedRights(RequestInfo requestInfo,
        ChatBannedRights defaultBannedRights,
        long selfUserId)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        // Editing the chat-wide permissions is governed by ban_users, like every other restriction.
        // See https://corefork.telegram.org/api/rights
        CheckAdminRights(requestInfo, r => r.BanUsers);
        if (_state.Broadcast)
        {
            RpcErrors.RpcErrors400.MegagroupRequired.ThrowRpcError();
        }
        Emit(new ChannelDefaultBannedRightsEditedEvent(requestInfo, defaultBannedRights, _state.ChannelId));
    }

    public void EditChannelPhoto(RequestInfo requestInfo,
        long? photoId,
        IMessageAction messageAction,
        long randomId)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        CheckAdminRights(requestInfo, r => r.ChangeInfo);

        Emit(new ChannelPhotoEditedEvent(requestInfo,
            _state.ChannelId,
            _state.Broadcast,
            photoId,
            messageAction,
            _state.LinkedChannelId,
            randomId
            ));
    }

    public void EditChannelTitle(RequestInfo requestInfo,
        string title,
        IMessageAction messageAction,
        long randomId)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        CheckAdminRights(requestInfo, r => r.ChangeInfo);

        Emit(new ChannelTitleEditedEvent(requestInfo,
            _state.ChannelId,
            _state.Broadcast,
            title,
            _state.LinkedChannelId,
            messageAction,
            randomId
            ));
    }

    public void IncrementParticipantCount()
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        var newParticipantCount = _state.ParticipantCount + 1;
        Emit(new IncrementParticipantCountEvent(_state.ChannelId, newParticipantCount));
    }

    public void ReadChannelLatestNonBotOutboxMessage(
        RequestInfo requestInfo,
        string sourceCommandId)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new ReadChannelLatestNoneBotOutboxMessageEvent(
            requestInfo,
            _state.LatestNonBotSenderPeerId,
            _state.LatestNonBotSenderMessageId,
            sourceCommandId));
    }

    public void SetDiscussionGroup(RequestInfo requestInfo,
        long broadcastChannelId,
        long? groupChannelId)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        CheckAdminRights(requestInfo, r => r.ChangeInfo);
        if (!_state.Broadcast)
        {
            RpcErrors.RpcErrors400.BroadcastIdInvalid.ThrowRpcError();
        }

        if (_state.LinkedChannelId == groupChannelId)
        {
            RpcErrors.RpcErrors400.LinkNotModified.ThrowRpcError();
        }

        var oldGroupChannelId = _state.LinkedChannelId;
        Emit(new DiscussionGroupUpdatedEvent(requestInfo, broadcastChannelId, groupChannelId, oldGroupChannelId));
    }

    [DoNotInheritRequestCommand]
    public void SetLinkedChannelId(RequestInfo requestInfo, long? linkedChannelId)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        if (linkedChannelId.HasValue && !_state.Broadcast)
        {
            // Linking a supergroup as the discussion group of a channel
            CheckAdminRights(requestInfo, r => r.ChangeInfo);
            if (_state.Forum)
            {
                RpcErrors.RpcErrors400.MegagroupIdInvalid.ThrowRpcError();
            }

            if (_state.LinkedChannelId.HasValue && _state.LinkedChannelId != linkedChannelId)
            {
                RpcErrors.RpcErrors400.MegagroupIdInvalid.ThrowRpcError();
            }

            if (_state.PreHistoryHidden)
            {
                RpcErrors.RpcErrors400.MegagroupPrehistoryHidden.ThrowRpcError();
            }
        }

        var oldLinkedChannelId = _state.LinkedChannelId;
        Emit(new LinkedChannelChangedEvent(requestInfo, _state.ChannelId, linkedChannelId, oldLinkedChannelId));
    }

    public void SetPinnedMsgId(int pinnedMsgId,
        bool pinned)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new NewMsgIdPinnedEvent(pinnedMsgId, pinned));
    }

    public void SetChannelPts(long senderPeerId,
        int pts,
        int messageId,
        int date)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new SetChannelPtsEvent(senderPeerId, pts, messageId, date));
    }

    public void ToggleChannelNoForwards(RequestInfo requestInfo, bool enabled)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        CheckAdminRights(requestInfo.UserId, _ => false, RpcErrors.RpcErrors400.ChatAdminRequired);
        if (_state.NoForwards == enabled)
        {
            RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
        }

        Emit(new ChannelNoForwardsChangedEvent(requestInfo, _state.ChannelId, enabled));
    }

    public void TogglePreHistoryHidden(RequestInfo requestInfo,
        bool hidden,
        long selfUserId)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        CheckAdminRights(selfUserId, r => r.ChangeInfo, RpcErrors.RpcErrors400.ChatAdminRequired);
        // The history of a discussion group must stay visible to commenters
        if (hidden && !_state.Broadcast && _state.LinkedChannelId.HasValue)
        {
            RpcErrors.RpcErrors400.ChatLinkExists.ThrowRpcError();
        }

        Emit(new PreHistoryHiddenChangedEvent(requestInfo, _state.ChannelId, hidden));
    }

    public void ToggleSignature(RequestInfo requestInfo, bool signatureEnabled, bool profilesEnabled)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        CheckAdminRights(requestInfo, rights => rights.ChangeInfo);
        // Signatures only exist in broadcast channels
        if (!_state.Broadcast)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        }

        // Author profiles are a part of the signatures and can not be enabled without them
        profilesEnabled &= signatureEnabled;
        if (_state.SignatureEnabled == signatureEnabled && _state.SignatureProfilesEnabled == profilesEnabled)
        {
            RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
        }

        Emit(new ChannelSignatureChangedEvent(requestInfo, _state.ChannelId, signatureEnabled, profilesEnabled));
    }

    public void ToggleAntiSpam(RequestInfo requestInfo, bool enabled)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        CheckAdminRights(requestInfo, rights => rights.DeleteMessages);
        if (_state.Broadcast)
        {
            RpcErrors.RpcErrors400.MegagroupRequired.ThrowRpcError();
        }
        if (_state.AntiSpam == enabled)
        {
            RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
        }

        Emit(new ChannelAntiSpamChangedEvent(requestInfo, _state.ChannelId, enabled));
    }

    public void ToggleSlowMode(RequestInfo requestInfo,
        int seconds,
        long selfUserId)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        // Slow mode requires the ban users admin right
        CheckAdminRights(selfUserId, r => r.BanUsers, RpcErrors.RpcErrors400.ChatAdminRequired);
        if (_state.Broadcast)
        {
            RpcErrors.RpcErrors400.MegagroupRequired.ThrowRpcError();
        }

        if (!AllowedSlowModeSeconds.Contains(seconds))
        {
            RpcErrors.RpcErrors400.SecondsInvalid.ThrowRpcError();
        }

        Emit(new SlowModeChangedEvent(requestInfo, _state.ChannelId, seconds));
    }

    public void UpdateChannelColor(RequestInfo requestInfo, PeerColor color, long? backgroundEmojiId, bool forProfile)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        CheckAdminRights(requestInfo, rights => rights.ChangeInfo);
        Emit(new ChannelColorUpdatedEvent(requestInfo, _state.ChannelId, color, backgroundEmojiId, forProfile));
    }

    public void UpdateChannelEmojiStatus(RequestInfo requestInfo, EmojiStatus? emojiStatus)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        CheckAdminRights(requestInfo, rights => rights.ChangeInfo);
        var oldEmojiStatus = _state.EmojiStatus;
        Emit(new ChannelEmojiStatusUpdatedEvent(requestInfo, _state.ChannelId, emojiStatus, oldEmojiStatus));
    }

    /// <summary>
    /// Replaces the <a href="https://corefork.telegram.org/api/fragment">usernames vector</a>
    /// (<c>channels.toggleUsername</c>, <c>channels.reorderUsernames</c>,
    /// <c>channels.deactivateAllUsernames</c>, attaching or detaching a Fragment collectible). The
    /// caller validates the edit with <see cref="UsernameListEditor"/>; <paramref name="oldUsernames"/>
    /// is the list it edited.
    /// </summary>
    public void SetChannelUsernames(RequestInfo requestInfo, List<UsernameItem> usernames,
        List<UsernameItem>? oldUsernames)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new ChannelUsernamesChangedEvent(requestInfo, _state.ChannelId, usernames, oldUsernames));
    }

    public void SetFake(bool fake)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new ChannelFakeHasSetEvent(fake));
    }

    public void UpdateChannelUserName(RequestInfo requestInfo,
            string userName)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        var oldUserName = _state.UserName;
        Emit(new ChannelUserNameChangedEvent(requestInfo,
            _state.ChannelId,
            userName,
            oldUserName));
    }


    /// <summary>
    /// Transfers ownership of this channel/supergroup to another member.
    /// See https://corefork.telegram.org/method/channels.editCreator
    /// </summary>
    public void EditChannelCreator(RequestInfo requestInfo, long newCreatorUserId, string newCreatorRank, int date)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        if (_state.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        if (_state.CreatorId != requestInfo.UserId)
        {
            RpcErrors.RpcErrors400.ChatAdminRequired.ThrowRpcError();
        }

        if (_state.IsMonoforum)
        {
            RpcErrors.RpcErrors400.ChannelMonoforumUnsupported.ThrowRpcError();
        }

        if (_state.CreatorId == newCreatorUserId)
        {
            RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
        }

        var oldCreatorUserId = _state.CreatorId;
        var isNewAdmin = !_state.ChatAdmins.ContainsKey(newCreatorUserId);
        Emit(new ChannelCreatorChangedEvent(
            requestInfo,
            _state.ChannelId,
            oldCreatorUserId,
            newCreatorUserId,
            newCreatorRank,
            isNewAdmin,
            date));
    }

    /// <summary>
    /// Associates (or clears) a regular stickerset for a supergroup.
    /// See https://corefork.telegram.org/method/channels.setStickers
    /// </summary>
    public void SetChannelStickerSet(
        RequestInfo requestInfo,
        long? stickerSetId,
        long? stickerSetAccessHash,
        string? stickerSetTitle,
        string? stickerSetShortName,
        int stickerSetCount,
        int stickerSetHash)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        if (_state.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        if (_state.Broadcast)
        {
            RpcErrors.RpcErrors400.MegagroupRequired.ThrowRpcError();
        }

        CheckAdminRights(requestInfo, r => r.ChangeInfo);
        Emit(new ChannelStickerSetUpdatedEvent(
            requestInfo,
            _state.ChannelId,
            stickerSetId,
            stickerSetAccessHash,
            stickerSetTitle,
            stickerSetShortName,
            stickerSetCount,
            stickerSetHash));
    }

    /// <summary>
    /// Converts a supergroup to a broadcast group (gigagroup).
    /// See https://corefork.telegram.org/method/channels.convertToGigagroup
    /// </summary>
    public void ConvertToGigagroup(RequestInfo requestInfo)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        if (_state.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        if (_state.CreatorId != requestInfo.UserId)
        {
            RpcErrors.RpcErrors400.ChatAdminRequired.ThrowRpcError();
        }

        if (_state.Broadcast)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        }

        if (_state.Forum)
        {
            RpcErrors.RpcErrors400.ForumEnabled.ThrowRpcError();
        }

        if (_state.Gigagroup)
        {
            RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
        }

        Emit(new ChannelConvertedToGigagroupEvent(requestInfo, _state.ChannelId));
    }

    /// <summary>
    /// Enables or disables forum topics in a supergroup.
    /// See https://corefork.telegram.org/method/channels.toggleForum
    /// </summary>
    public void ToggleForum(RequestInfo requestInfo, bool enabled, bool tabs)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        if (_state.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        if (_state.CreatorId != requestInfo.UserId)
        {
            RpcErrors.RpcErrors400.ChatAdminRequired.ThrowRpcError();
        }

        if (_state.Broadcast)
        {
            RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
        }

        if (_state.LinkedChannelId.HasValue)
        {
            RpcErrors.RpcErrors400.ChatDiscussionUnallowed.ThrowRpcError();
        }

        var forumTabs = enabled && tabs;
        if (_state.Forum == enabled && _state.ForumTabs == forumTabs)
        {
            RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
        }

        Emit(new ChannelForumToggledEvent(requestInfo, _state.ChannelId, enabled, forumTabs));
    }

    /// <summary>
    /// Sets whether users must join a discussion group before commenting on linked channel posts.
    /// See https://corefork.telegram.org/method/channels.toggleJoinToSend
    /// </summary>
    public void ToggleJoinToSend(RequestInfo requestInfo, bool enabled)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        if (_state.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        CheckAdminRights(requestInfo, r => r.ChangeInfo);
        if (_state.JoinToSend == enabled)
        {
            RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
        }

        Emit(new ChannelJoinToSendUpdatedEvent(requestInfo, _state.ChannelId, enabled));
    }

    /// <summary>
    /// Sets the auto-delete message TTL period (in seconds, 0 disables) for this channel/supergroup.
    /// See https://corefork.telegram.org/method/messages.setHistoryTTL
    /// </summary>
    public void SetChannelTtlPeriod(RequestInfo requestInfo, int ttlPeriod)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        if (_state.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        CheckAdminRights(requestInfo, r => r.DeleteMessages);
        Emit(new ChannelTtlPeriodUpdatedEvent(requestInfo, _state.ChannelId, ttlPeriod));
    }

    [DisableAutoGeneration]
    public void EnableMonoforum(RequestInfo requestInfo, long channelId, bool isMonoforum, bool broadcastMessagesAllowed, long? linkedMonoforumId, long? sendPaidMessagesStars = null)
    {
        Emit(new MonoforumEnabledEvent(requestInfo, channelId, isMonoforum, broadcastMessagesAllowed, linkedMonoforumId, sendPaidMessagesStars));
    }

        protected override Task<ChannelSnapshot> CreateSnapshotAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(new ChannelSnapshot(_state.Broadcast,
            _state.ChannelId,
            _state.AccessHash,
            _state.Title,
            _state.CreatorId,
            _state.PhotoId,
            _state.PreHistoryHidden,
            _state.MaxMessageId,
            _state.BotUserIdList,
            _state.LatestNonBotSenderPeerId,
            _state.LatestNonBotSenderMessageId,
            _state.DefaultBannedRights,
            _state.SlowModeSeconds,
            _state.LastSendDate,
            _state.ChatAdmins.Select(p => p.Value).ToList(),
            _state.PinnedMsgId,
            _state.Photo,
            _state.LinkedChannelId,
            _state.UserName,
            _state.Forum,
            _state.ForumTabs,
            _state.MaxTopicId,
            _state.TtlPeriod,
            _state.MigratedFromChatId,
            _state.MigratedMaxId,
            _state.NoForwards,
            _state.IsFirstChatInviteCreated,
            _state.RequestsPending,
            _state.RecentRequesters?.ToList() ?? [],
            _state.SignatureEnabled,
            _state.ParticipantCount,
            _state.Color,
            _state.HasLink,
            _state.IsDeleted,
            _state.WallPaperId,
            _state.ThemeEmoticon,
            _state.WallPaperSettings,
            _state.IsGeoGroup,
            _state.TopMessageId,
            _state.StickerSetId,
            _state.EmojiStickerSetId,
            _state.EmojiStatus,
            _state.ParticipantsHidden,
            _state.JoinRequest,
            _state.ProfileColor,
            _state.Autotranslation,
            _state.AntiSpam,
            _state.Level,
            _state.BoostsToUnblockRestrictions,
            _state.RestrictedSponsored,
            _state.MainProfileTab,
            _state.Gigagroup,
            _state.JoinToSend,
            _state.SignatureProfilesEnabled,
            _state.GuardBotId,
            _state.ApplyToInvites,
            _state.ReactionType,
            _state.AvailableReactions,
            _state.AllowCustomReaction,
            _state.PaidReactionsEnabled,
            _state.ReactionsLimit
        ));
    }
    protected override Task LoadSnapshotAsync(ChannelSnapshot snapshot,
        ISnapshotMetadata metadata,
        CancellationToken cancellationToken)
    {
        _state.LoadFromSnapshot(snapshot);
        return Task.CompletedTask;
    }
    private void CheckAdminRights(RequestInfo requestInfo, Func<ChatAdminRights, bool> rightsToCheck,
        RpcError? rpcError = null /*string errorMessage = RpcErrorMessages.ChatAdminRequired*/)
    {
        CheckAdminRights(requestInfo.UserId, rightsToCheck, rpcError);
    }

    private void CheckAdminRights(long userId, Func<ChatAdminRights, bool> rightsToCheck,
        RpcError? rpcError = null /*string errorMessage = RpcErrorMessages.ChatAdminRequired*/)
    {
        if (_state.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        if (_state.CreatorId != userId)
        {
            var admin = _state.GetAdmin(userId);

            if (admin == null)
            {
                (rpcError ?? RpcErrors.RpcErrors400.ChatAdminRequired).ThrowRpcError();
            }

            if (admin!.UserId != _state.CreatorId)
            {
                var rights = rightsToCheck(admin.AdminRights);
                if (!rights)
                {
                    (rpcError ?? RpcErrors.RpcErrors400.ChatAdminRequired).ThrowRpcError();
                }
            }
        }
    }

    private void CheckBannedRights(RequestInfo requestInfo, bool bannedRights, RpcError? rpcError = null)
    {
        if (_state.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        CheckBannedRights(requestInfo.UserId, bannedRights, rpcError);
    }

    private void CheckBannedRights(long userId, bool bannedRights,
        RpcError? rpcError = null /*string errorMessage = RpcErrorMessages.ChatAdminRequired*/)
    {
        if (_state.CreatorId != userId)
        {
            if (bannedRights)
            {
                (rpcError ?? RpcErrors.RpcErrors400.ChatAdminRequired).ThrowRpcError();
            }
        }
    }
}
