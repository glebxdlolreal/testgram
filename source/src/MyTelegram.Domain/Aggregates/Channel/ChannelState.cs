namespace MyTelegram.Domain.Aggregates.Channel;

public class ChannelState : AggregateState<ChannelAggregate, ChannelId, ChannelState>,
    IApply<ChannelCreatedEvent>,
    //IApply<StartSendChannelMessageEvent>,
    //IApply<StartInviteToChannelEvent>,
    IApply<IncrementParticipantCountEvent>,
    IApply<DiscussionGroupUpdatedEvent>,
    IApply<ReadChannelLatestNoneBotOutboxMessageEvent>,
    IApply<ChannelTitleEditedEvent>,
    IApply<ChannelAboutEditedEvent>,
    IApply<ChannelDefaultBannedRightsEditedEvent>,
    IApply<SetChannelPtsEvent>,
    IApply<SlowModeChangedEvent>,
    IApply<PreHistoryHiddenChangedEvent>,
    IApply<ChannelAdminRightsEditedEvent>,
    IApply<NewMsgIdPinnedEvent>,
    IApply<ChannelPhotoEditedEvent>,
    IApply<ChannelUserNameChangedEvent>,
    IApply<ChannelUsernamesChangedEvent>,
    IApply<ChannelFakeHasSetEvent>,
    IApply<CheckChannelStateCompletedEvent>,
    IApply<ChannelNoForwardsChangedEvent>,
    //IApply<ChatJoinRequestHiddenEvent>,
    IApply<ChannelSignatureChangedEvent>,
    IApply<ChannelColorUpdatedEvent>,
    IApply<ChannelEmojiStatusUpdatedEvent>,
    //IApply<ChatInviteRequestPendingUpdatedEvent>,
    IApply<LinkedChannelChangedEvent>,
    IApply<ChannelDeletedEvent>,
    IApply<ChannelParticipantCountChangedEvent>,
    IApply<ChannelTopMessageIdUpdatedEvent>,
    IApply<ChannelParticipantsHiddenUpdatedEvent>,
    IApply<ChannelAutotranslationUpdatedEvent>,
    IApply<ChannelAntiSpamChangedEvent>,
    IApply<ChannelAvailableReactionsChangedEvent>,
    IApply<ChannelJoinRequestUpdatedEvent>,
    IApply<ChannelAdminRemovedEvent>,
    IApply<MonoforumEnabledEvent>,
    IApply<ChannelBoostLevelUpdatedEvent>,
    IApply<ChannelBoostsToUnblockRestrictionsUpdatedEvent>,
    IApply<ChannelEmojiStickersUpdatedEvent>,
    IApply<ChannelSponsoredMessagesRestrictedEvent>,
    IApply<ChannelLocationEditedEvent>,
    IApply<ChannelMainProfileTabUpdatedEvent>,
    IApply<ChannelCreatorChangedEvent>,
    IApply<ChannelStickerSetUpdatedEvent>,
    IApply<ChannelConvertedToGigagroupEvent>,
    IApply<ChannelForumToggledEvent>,
    IApply<ChannelJoinToSendUpdatedEvent>,
    IApply<ChannelTtlPeriodUpdatedEvent>
{
    public Dictionary<long, ChatAdmin> ChatAdmins { get; private set; } = [];
    public static ChatBannedRights InitRights => ChatBannedRights.CreateDefaultBannedRights();
    public List<long> BotUserIdList { get; private set; } = [];
    public bool Broadcast { get; private set; }
    public long ChannelId { get; private set; }
    public long AccessHash { get; private set; }
    public string Title { get; private set; } = null!;
    public long CreatorId { get; private set; }
    public ChatBannedRights? DefaultBannedRights { get; private set; }
    public int LastSendDate { get; private set; }
    public int LatestNonBotSenderMessageId { get; private set; }
    public long LatestNonBotSenderPeerId { get; private set; }
    public long? LinkedChannelId { get; private set; }
    public int MaxMessageId { get; private set; }
    public byte[]? Photo { get; private set; }
    public int PinnedMsgId { get; private set; }
    public bool PreHistoryHidden { get; private set; }
    public int SlowModeSeconds { get; private set; }
    public string? UserName { get; private set; }
    public bool Forum { get; private set; }
    public bool ForumTabs { get; private set; }
    public int MaxTopicId { get; private set; }
    public int? TtlPeriod { get; private set; }
    public long? PhotoId { get; private set; }
    public long? MigratedFromChatId { get; private set; }
    public int? MigratedMaxId { get; private set; }
    public bool NoForwards { get; private set; }
    public bool IsFirstChatInviteCreated { get; private set; }
    public int? RequestsPending { get; private set; }
    public List<long>? RecentRequesters { get; private set; } =
        new(MyTelegramConsts.ChatInviteRecentRequesterMaxCount);
    public bool SignatureEnabled { get; private set; }
    public bool SignatureProfilesEnabled { get; private set; }
    public int ParticipantCount { get; private set; }
    public PeerColor? Color { get; private set; }
    public PeerColor? ProfileColor { get; private set; }
    public bool HasLink { get; private set; }
    public bool IsDeleted { get; private set; }
    public long? WallPaperId { get; private set; }
    public string? ThemeEmoticon { get; private set; }
    public WallPaperSettings? WallPaperSettings { get; private set; }
    public bool IsGeoGroup { get; private set; }
    public int TopMessageId { get; private set; }
    public long? StickerSetId { get; private set; }
    public long? EmojiStickerSetId { get; private set; }
    public EmojiStatus? EmojiStatus { get; private set; }
    public bool Verified { get; private set; }
    public bool ParticipantsHidden { get; private set; }
    public bool Autotranslation { get; private set; }
    public bool AntiSpam { get; private set; }
    public ReactionType ReactionType { get; private set; }
    public List<string>? AvailableReactions { get; private set; }
    public bool AllowCustomReaction { get; private set; }
    public int? ReactionsLimit { get; private set; }
    public bool PaidReactionsEnabled { get; private set; }
    public bool JoinRequest { get; private set; }
    public long? GuardBotId { get; private set; }
    public bool ApplyToInvites { get; private set; }
    public bool IsMonoforum { get; private set; }
    public bool BroadcastMessagesAllowed { get; private set; }
    public long? LinkedMonoforumId { get; private set; }
    public long? SendPaidMessagesStars { get; private set; }
    public int Date { get; private set; }
    public int Level { get; private set; }
    public int BoostsToUnblockRestrictions { get; private set; }
    public bool RestrictedSponsored { get; private set; }
    public string? MainProfileTab { get; private set; }
    public bool Gigagroup { get; private set; }
    public bool JoinToSend { get; private set; }

    public void Apply(ChannelAboutEditedEvent aggregateEvent)
    {
    }

    public void Apply(ChannelAdminRightsEditedEvent aggregateEvent)
    {
        var admin = GetAdmin(aggregateEvent.UserId);
        if (admin != null)
        {
            if (aggregateEvent.AdminRights.HasNoRights())
            {
                ChatAdmins.Remove(admin.UserId, out _);
            }
            else
            {
                // Replace the admin item to update rank/promoted-by as well
                ChatAdmins[admin.UserId] = new ChatAdmin(admin.PromotedBy,
                    admin.CanEdit,
                    admin.UserId,
                    aggregateEvent.AdminRights,
                    aggregateEvent.Rank ?? admin.Rank);
            }
        }
        else
        {
            admin = new ChatAdmin(aggregateEvent.PromotedBy,
                aggregateEvent.CanEdit,
                aggregateEvent.UserId,
                aggregateEvent.AdminRights,
                aggregateEvent.Rank);
            ChatAdmins.TryAdd(admin.UserId, admin);

            if (aggregateEvent.IsBot)
            {
                BotUserIdList.Add(aggregateEvent.UserId);
            }
        }
    }

    public void Apply(ChannelEmojiStatusUpdatedEvent aggregateEvent)
    {
        EmojiStatus = aggregateEvent.EmojiStatus;
    }

    public void Apply(ChannelColorUpdatedEvent aggregateEvent)
    {
        if (aggregateEvent.ForProfile)
        {
            ProfileColor = aggregateEvent.Color;
        }
        else
        {
            Color = aggregateEvent.Color;
        }
    }

    public void Apply(ChannelCreatedEvent aggregateEvent)
    {
        ChannelId = aggregateEvent.ChannelId;
        AccessHash = aggregateEvent.AccessHash;
        Title = aggregateEvent.Title;
        CreatorId = aggregateEvent.CreatorId;
        Broadcast = aggregateEvent.Broadcast;
        TtlPeriod = aggregateEvent.TtlPeriod;
        PhotoId = aggregateEvent.PhotoId;
        MigratedFromChatId = aggregateEvent.MigratedFromChatId;
        MigratedMaxId = aggregateEvent.MigratedMaxId;
        ParticipantCount = 1;
        IsGeoGroup = aggregateEvent.GeoPoint != null;
        Forum = aggregateEvent.Forum;
        ForumTabs = aggregateEvent.ForumTabs;
        ChatAdmins = new Dictionary<long, ChatAdmin>
        {
            { CreatorId, new ChatAdmin(CreatorId, true, CreatorId, ChatAdminRights.GetCreatorRights(), string.Empty) }
        };
        Date = aggregateEvent.Date;
    }

    public void Apply(ChannelDefaultBannedRightsEditedEvent aggregateEvent)
    {
        DefaultBannedRights = aggregateEvent.DefaultBannedRights;
    }

    public void Apply(ChannelDeletedEvent aggregateEvent)
    {
        IsDeleted = true;
    }

    public void Apply(ChannelNoForwardsChangedEvent aggregateEvent)
    {
        NoForwards = aggregateEvent.Enabled;
    }

    public void Apply(ChannelParticipantCountChangedEvent aggregateEvent)
    {
        ParticipantCount = aggregateEvent.NewParticipantCount;
    }

    public void Apply(ChannelPhotoEditedEvent aggregateEvent)
    {
        PhotoId = aggregateEvent.PhotoId;
    }

    public void Apply(ChannelSignatureChangedEvent aggregateEvent)
    {
        SignatureEnabled = aggregateEvent.SignatureEnabled;
        SignatureProfilesEnabled = aggregateEvent.ProfilesEnabled;
    }

    public void Apply(ChannelTitleEditedEvent aggregateEvent)
    {
        Title = aggregateEvent.Title;
    }

    /// <summary>
    /// The usernames vector lives in the read model only; the aggregate keeps no copy of it.
    /// </summary>
    public void Apply(ChannelFakeHasSetEvent aggregateEvent)
    {
    }

    public void Apply(ChannelUsernamesChangedEvent aggregateEvent)
    {
    }

    public void Apply(ChannelUserNameChangedEvent aggregateEvent)
    {
        UserName = aggregateEvent.UserName;
    }

    //public void Apply(ChatInviteRequestPendingUpdatedEvent aggregateEvent)
    //{
    //    RequestsPending = aggregateEvent.RequestsPending;
    //    RecentRequesters = aggregateEvent.RecentRequesters;
    //}

    //public void Apply(ChatJoinRequestHiddenEvent aggregateEvent)
    //{
    //    RequestsPending = aggregateEvent.RequestsPending;
    //    RecentRequesters = aggregateEvent.RecentRequesters;
    //}

    public void Apply(CheckChannelStateCompletedEvent aggregateEvent)
    {
        LatestNonBotSenderPeerId = aggregateEvent.SenderPeerId;
        LatestNonBotSenderMessageId = aggregateEvent.MessageId;

        LastSendDate = aggregateEvent.Date;
    }

    public void Apply(DiscussionGroupUpdatedEvent aggregateEvent)
    {
        LinkedChannelId = aggregateEvent.GroupChannelId;
    }

    public void Apply(IncrementParticipantCountEvent aggregateEvent)
    {
        ParticipantCount = aggregateEvent.NewParticipantCount;
    }

    public void Apply(LinkedChannelChangedEvent aggregateEvent)
    {
        LinkedChannelId = aggregateEvent.LinkedChannelId;
        HasLink = aggregateEvent.LinkedChannelId.HasValue;
    }

    public void Apply(NewMsgIdPinnedEvent aggregateEvent)
    {
        PinnedMsgId = aggregateEvent.PinnedMsgId;
    }

    public void Apply(PreHistoryHiddenChangedEvent aggregateEvent)
    {
        PreHistoryHidden = aggregateEvent.Hidden;
    }

    public void Apply(ReadChannelLatestNoneBotOutboxMessageEvent aggregateEvent)
    {
    }

    public void Apply(SetChannelPtsEvent aggregateEvent)
    {
    }

    public void Apply(SlowModeChangedEvent aggregateEvent)
    {
        SlowModeSeconds = aggregateEvent.Seconds;
    }

    //public void Apply(StartInviteToChannelEvent aggregateEvent)
    //{
    //    foreach (var memberUid in aggregateEvent.MemberUidList)
    //    {
    //        if (memberUid > MyTelegramConsts.BotUserInitId)
    //        {
    //            if (!BotUserIdList.Contains(memberUid))
    //            {
    //                BotUserIdList.Add(memberUid);
    //            }
    //        }
    //    }
    //}

    //public void Apply(StartSendChannelMessageEvent aggregateEvent)
    //{
    //    MaxMessageId = aggregateEvent.MessageId;
    //    if (!aggregateEvent.SenderIsBot)
    //    {
    //        LatestNonBotSenderPeerId = aggregateEvent.SenderPeerId;
    //        LatestNonBotSenderMessageId = aggregateEvent.MessageId;
    //    }

    //    LastSendDate = aggregateEvent.Date;
    //}

    public ChatAdmin? GetAdmin(long adminId)
    {
        ChatAdmins.TryGetValue(adminId, out var admin);

        return admin;
    }

    public ChatBannedRights GetDefaultBannedRights()
    {
        return DefaultBannedRights ?? InitRights;
    }

    public void LoadFromSnapshot(ChannelSnapshot snapshot)
    {
        ChannelId = snapshot.ChannelId;
        AccessHash = snapshot.AccessHash;
        Title = snapshot.Title;
        Broadcast = snapshot.Broadcast;
        CreatorId = snapshot.CreatorUid;
        MaxMessageId = snapshot.MaxMessageId;
        PreHistoryHidden = snapshot.PreHistoryHidden;
        BotUserIdList = new List<long>(snapshot.BotUidList);
        LatestNonBotSenderPeerId = snapshot.LatestNoneBotSenderPeerId;
        LatestNonBotSenderMessageId = snapshot.LatestNoneBotSenderMessageId;
        DefaultBannedRights = snapshot.DefaultBannedRights;
        SlowModeSeconds = snapshot.SlowModeSeconds;
        LastSendDate = snapshot.LastSendDate;
        PinnedMsgId = snapshot.PinnedMsgId;
        Photo = snapshot.Photo;
        LinkedChannelId = snapshot.LinkedChannelId;
        UserName = snapshot.UserName;
        Forum = snapshot.Forum;
        ForumTabs = snapshot.ForumTabs;
        MaxTopicId = snapshot.MaxTopicId;
        TtlPeriod = snapshot.TtlPeriod;
        MigratedFromChatId = snapshot.MigratedFromChatId;
        MigratedMaxId = snapshot.MigratedMaxId;
        NoForwards = snapshot.NoForwards;
        IsFirstChatInviteCreated = snapshot.IsFirstChatInviteCreated;

        ChatAdmins = snapshot.AdminList.ToDictionary(k => k.UserId);

        RequestsPending = snapshot.RequestsPending;
        RecentRequesters = snapshot.RecentRequesters ?? new List<long>();
        SignatureEnabled = snapshot.SignatureEnabled;

        ParticipantCount = snapshot.ParticipantCount;
        Color = snapshot.Color;
        ProfileColor = snapshot.ProfileColor;
        HasLink = snapshot.HasLink;
        IsDeleted = snapshot.IsDeleted;

        WallPaperId = snapshot.WallPaperId;
        ThemeEmoticon = snapshot.ThemeEmoticon;
        WallPaperSettings = snapshot.WallPaperSettings;
        IsGeoGroup = snapshot.IsGeoGroup;
        TopMessageId = snapshot.TopMessageId;
        StickerSetId = snapshot.StickerSetId;
        EmojiStickerSetId = snapshot.EmojiStickerSetId;
        EmojiStatus = snapshot.EmojiStatus;
        ParticipantsHidden = snapshot.ParticipantsHidden;
        JoinRequest = snapshot.JoinRequest;
        GuardBotId = snapshot.GuardBotId;
        ApplyToInvites = snapshot.ApplyToInvites;
        Autotranslation = snapshot.Autotranslation;
        AntiSpam = snapshot.AntiSpam;
        Level = snapshot.Level;
        BoostsToUnblockRestrictions = snapshot.BoostsToUnblockRestrictions;
        RestrictedSponsored = snapshot.RestrictedSponsored;
        MainProfileTab = snapshot.MainProfileTab;
        Gigagroup = snapshot.Gigagroup;
        JoinToSend = snapshot.JoinToSend;
        SignatureProfilesEnabled = snapshot.SignatureProfilesEnabled;
        ReactionType = snapshot.ReactionType;
        AvailableReactions = snapshot.AvailableReactions;
        AllowCustomReaction = snapshot.AllowCustomReaction;
        PaidReactionsEnabled = snapshot.PaidReactionsEnabled;
        ReactionsLimit = snapshot.ReactionsLimit;
    }
    public void Apply(ChannelTopMessageIdUpdatedEvent aggregateEvent)
    {
        TopMessageId = aggregateEvent.TopMessageId;
    }
    public void Apply(ChannelParticipantsHiddenUpdatedEvent aggregateEvent)
    {
        ParticipantsHidden = aggregateEvent.Enabled;
    }
    public void Apply(ChannelAntiSpamChangedEvent aggregateEvent)
    {
        AntiSpam = aggregateEvent.Enabled;
    }

    public void Apply(ChannelAutotranslationUpdatedEvent aggregateEvent)
    {
        Autotranslation = aggregateEvent.Enabled;
    }
    public void Apply(ChannelAvailableReactionsChangedEvent aggregateEvent)
    {
        ReactionType = aggregateEvent.ReactionType;
        AvailableReactions = aggregateEvent.AvailableReactions;
        AllowCustomReaction = aggregateEvent.AllowCustom;
        PaidReactionsEnabled = aggregateEvent.PaidEnabled;
        ReactionsLimit = aggregateEvent.ReactionsLimit ?? ReactionsLimit;
    }
    public void Apply(ChannelJoinRequestUpdatedEvent aggregateEvent)
    {
        JoinRequest = aggregateEvent.Enabled;
        GuardBotId = aggregateEvent.GuardBotId;
        ApplyToInvites = aggregateEvent.ApplyToInvites;
    }
    public void Apply(ChannelAdminRemovedEvent aggregateEvent)
    {
        ChatAdmins = aggregateEvent.AdminList.ToDictionary(k => k.UserId);
    }
    public void Apply(MonoforumEnabledEvent aggregateEvent)
    {
        IsMonoforum = aggregateEvent.IsMonoforum;
        BroadcastMessagesAllowed = aggregateEvent.BroadcastMessagesAllowed;
        LinkedMonoforumId = aggregateEvent.LinkedMonoforumId;
        SendPaidMessagesStars = aggregateEvent.SendPaidMessagesStars;
    }

    public void Apply(ChannelBoostLevelUpdatedEvent aggregateEvent)
    {
        Level = aggregateEvent.Level;
    }

    public void Apply(ChannelBoostsToUnblockRestrictionsUpdatedEvent aggregateEvent)
    {
        BoostsToUnblockRestrictions = aggregateEvent.Boosts;
    }

    public void Apply(ChannelEmojiStickersUpdatedEvent aggregateEvent)
    {
        EmojiStickerSetId = aggregateEvent.StickerSetId;
    }

    public void Apply(ChannelSponsoredMessagesRestrictedEvent aggregateEvent)
    {
        RestrictedSponsored = aggregateEvent.Restricted;
    }

    public void Apply(ChannelLocationEditedEvent aggregateEvent)
    {
        IsGeoGroup = aggregateEvent.GeoPoint != null;
    }

    public void Apply(ChannelMainProfileTabUpdatedEvent aggregateEvent)
    {
        MainProfileTab = aggregateEvent.MainProfileTab;
    }

    public void Apply(ChannelCreatorChangedEvent aggregateEvent)
    {
        var oldCreatorRank = ChatAdmins.TryGetValue(aggregateEvent.OldCreatorUserId, out var oldAdmin)
            ? oldAdmin.Rank
            : string.Empty;
        var existingNewRank = ChatAdmins.TryGetValue(aggregateEvent.NewCreatorUserId, out var existingNewAdmin)
            ? existingNewAdmin.Rank
            : string.Empty;

        CreatorId = aggregateEvent.NewCreatorUserId;

        var oldCreatorRights = ChatAdminRights.GetCreatorRights();
        if (oldAdmin != null)
        {
            oldCreatorRights.Anonymous = oldAdmin.AdminRights.Anonymous;
        }

        ChatAdmins[aggregateEvent.OldCreatorUserId] = new ChatAdmin(
            aggregateEvent.NewCreatorUserId,
            true,
            aggregateEvent.OldCreatorUserId,
            oldCreatorRights,
            oldCreatorRank);

        var newCreatorRights = ChatAdminRights.GetCreatorRights();
        if (existingNewAdmin != null)
        {
            newCreatorRights.Anonymous = existingNewAdmin.AdminRights.Anonymous;
        }

        var rank = !string.IsNullOrEmpty(aggregateEvent.NewCreatorRank)
            ? aggregateEvent.NewCreatorRank
            : existingNewRank;
        ChatAdmins[aggregateEvent.NewCreatorUserId] = new ChatAdmin(
            aggregateEvent.NewCreatorUserId,
            true,
            aggregateEvent.NewCreatorUserId,
            newCreatorRights,
            rank);
    }

    public void Apply(ChannelStickerSetUpdatedEvent aggregateEvent)
    {
        StickerSetId = aggregateEvent.StickerSetId;
    }

    public void Apply(ChannelConvertedToGigagroupEvent aggregateEvent)
    {
        Gigagroup = true;
    }

    public void Apply(ChannelForumToggledEvent aggregateEvent)
    {
        Forum = aggregateEvent.Enabled;
        ForumTabs = aggregateEvent.ForumTabs;
    }

    public void Apply(ChannelJoinToSendUpdatedEvent aggregateEvent)
    {
        JoinToSend = aggregateEvent.Enabled;
    }

    public void Apply(ChannelTtlPeriodUpdatedEvent aggregateEvent)
    {
        TtlPeriod = aggregateEvent.TtlPeriod > 0 ? aggregateEvent.TtlPeriod : null;
    }
}
