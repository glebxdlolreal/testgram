using MyTelegram.Domain.Aggregates.AntiSpamCompletion;

namespace MyTelegram.ReadModel.Impl;
public class ChannelReadModel : IChannelReadModel,
    IAmReadModelFor<AntiSpamCompletionAggregate, AntiSpamCompletionId, AntiSpamCompletionCreatedEvent>,
    IAmReadModelFor<AntiSpamCompletionAggregate, AntiSpamCompletionId, AntiSpamCompletionTopRepairedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelCreatedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, IncrementParticipantCountEvent>,

    //IAmReadModelFor<MessageSaga, MessageSagaId, SendChannelMessageSuccessEvent>,

    //IAmReadModelFor<ChannelAggregate, ChannelId, StartSendChannelMessageEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelTitleEditedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelAboutEditedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, SetChannelPtsEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelDefaultBannedRightsEditedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, SlowModeChangedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelAdminRightsEditedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelPhotoEditedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelUserNameChangedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelUsernamesChangedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelFakeHasSetEvent>,
    IAmReadModelFor<ChannelMemberAggregate, ChannelMemberId, ChannelMemberLeftEvent>,
    IAmReadModelFor<ChannelMemberAggregate, ChannelMemberId, ChannelMemberBannedRightsChangedEvent>,
    //IAmReadModelFor<ChannelMemberAggregate, ChannelMemberId, ChannelMemberJoinedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, DiscussionGroupUpdatedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelNoForwardsChangedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelSignatureChangedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelColorUpdatedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelEmojiStatusUpdatedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, LinkedChannelChangedEvent>,

    IAmReadModelFor<DeleteChannelMessagesSaga, DeleteChannelMessagesSagaId, DeleteChannelMessagesCompletedSagaEvent>,
    IAmReadModelFor<DeleteChannelMessagesSaga, DeleteChannelMessagesSagaId, DeleteChannelHistoryCompletedSagaEvent>,
    IAmReadModelFor<DeleteReplyMessagesSaga, DeleteReplyMessagesSagaId, DeleteReplyMessagesCompletedSagaEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelDeletedEvent>,
    IAmReadModelFor<ChannelMemberAggregate, ChannelMemberId, ChannelMemberCreatedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelParticipantCountChangedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelTopMessageIdUpdatedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, PreHistoryHiddenChangedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelParticipantsHiddenUpdatedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelAntiSpamChangedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelAutotranslationUpdatedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelAvailableReactionsChangedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelJoinRequestUpdatedEvent>,
	    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelAdminRemovedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, MonoforumEnabledEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelBoostLevelUpdatedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelBoostsToUnblockRestrictionsUpdatedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelEmojiStickersUpdatedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelSponsoredMessagesRestrictedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelLocationEditedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelMainProfileTabUpdatedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelCreatorChangedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelStickerSetUpdatedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelConvertedToGigagroupEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelForumToggledEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelJoinToSendUpdatedEvent>,
    IAmReadModelFor<ChannelAggregate, ChannelId, ChannelTtlPeriodUpdatedEvent>
{
    public string? About { get; private set; }
    public long AccessHash { get; private set; }
    public GeoPoint? GeoPoint { get; private set; }
    public string? Address { get; private set; }
    //public ChatAdminRights AdminRights { get; private set; }
    public virtual List<ChatAdmin> AdminList { get; protected set; } = new();
    public List<long> Bots { get; private set; } = new();

    public bool Broadcast { get; private set; }
    public long ChannelId { get; private set; }
    public long CreatorId { get; private set; }
    public int Date { get; private set; }
    public virtual ChatBannedRights? DefaultBannedRights { get; protected set; }
    public virtual string Id { get; private set; } = null!;
    public int LastSendDate { get; private set; }
    public long LastSenderPeerId { get; private set; }
    public bool MegaGroup { get; private set; }
    public int? ParticipantsCount { get; private set; }
    //public byte[]? Photo { get; private set; }
    public int Pts { get; private set; }
    public bool Signatures { get; private set; }
    public bool SlowModeEnabled { get; private set; }

    public string Title { get; private set; } = null!;
    //public string Link { get; private set; }
    //public string TopMessageBoxId { get; private set; }

    public int TopMessageId { get; private set; }
    public string? UserName { get; private set; }
    public bool Verified { get; private set; }
    public bool Fake { get; private set; }
    public bool Scam { get; private set; }
    public long? LinkedChatId { get; private set; }

    public bool Forum { get; private set; }
    public bool ForumTabs { get; private set; }
    public int? TtlPeriod { get; private set; }
    public long? PhotoId { get; private set; }
    public bool NoForwards { get; private set; }
    public PeerColor? Color { get; private set; }
    public PeerColor? ProfileColor { get; private set; }
    public long? BackgroundEmojiId { get; private set; }
    public int? Level { get; private set; }
    public bool HasLink { get; private set; }
    public bool IsDeleted { get; private set; }
    public EmojiStatus? EmojiStatus { get; private set; }
    public bool SignatureProfiles { get; private set; }
    public int? SubscriptionUntilDate { get; private set; }
    public bool HiddenPreHistory { get; private set; }
    public List<UsernameInfo>? Usernames { get; private set; }
    public bool ParticipantsHidden { get; private set; }
    public bool Autotranslation { get; private set; }
    public bool AntiSpam { get; private set; }
    public bool Gigagroup { get; private set; }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ChannelAggregate, ChannelId, ChannelAntiSpamChangedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        AntiSpam = domainEvent.AggregateEvent.Enabled;
        return Task.CompletedTask;
    }
    public bool JoinToSend { get; private set; }
    public bool JoinRequest { get; private set; }
    public long? GuardBotId { get; private set; }
    public bool ApplyToInvites { get; private set; }
    public bool IsMonoforum { get; private set; }
    public bool BroadcastMessagesAllowed { get; private set; }
    public long? LinkedMonoforumId { get; private set; }
    public bool PaidReactionsEnabled { get; private set; }
    public string? MainProfileTab { get; private set; }
    public long? SendPaidMessagesStars { get; private set; }
    public int BoostsToUnblockRestrictions { get; private set; }
    public bool RestrictedSponsored { get; private set; }
    public long? EmojiStickerSetId { get; private set; }
    public long? StickerSetId { get; private set; }

    //public ReactionType ReactionType { get; private set; }
    //public bool AllowCustomReaction { get; private set; }
    //public List<string>? AvailableReactions { get; private set; }
    public virtual long? Version { get; set; }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ChannelAggregate, ChannelId, ChannelAboutEditedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        About = domainEvent.AggregateEvent.About;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ChannelAggregate, ChannelId, ChannelAdminRightsEditedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        if (domainEvent.AggregateEvent.IsNewAdmin)
        {
            AdminList.Add(new ChatAdmin(domainEvent.AggregateEvent.PromotedBy, domainEvent.AggregateEvent.CanEdit, domainEvent.AggregateEvent.UserId, domainEvent.AggregateEvent.AdminRights, domainEvent.AggregateEvent.Rank));
        }
        else
        {
            var adminIndex = AdminList.FindIndex(p => p.UserId == domainEvent.AggregateEvent.UserId);
            if (adminIndex >= 0)
            {
                var admin = AdminList[adminIndex];
                AdminList[adminIndex] = new ChatAdmin(admin.PromotedBy,
                    admin.CanEdit,
                    admin.UserId,
                    domainEvent.AggregateEvent.AdminRights,
                    domainEvent.AggregateEvent.Rank ?? admin.Rank);
            }
        }

        if (domainEvent.AggregateEvent.RemoveAdminFromList)
        {
            AdminList.RemoveAll(p => p.UserId == domainEvent.AggregateEvent.UserId);
        }

        //var admin = AdminList.FirstOrDefault(p => p.UserId == domainEvent.AggregateEvent.UserId);
        //if (admin != null)
        //{
        //    if (domainEvent.AggregateEvent.AdminRights.HasNoRights())
        //    {
        //        AdminList.Remove(admin);
        //    }
        //    else
        //    {
        //        admin.SetAdminRights(domainEvent.AggregateEvent.AdminRights);
        //    }
        //}
        //else
        //{
        //    AdminList.Add(new ChatAdmin(domainEvent.AggregateEvent.PromotedBy,
        //        domainEvent.AggregateEvent.CanEdit,
        //        domainEvent.AggregateEvent.UserId,
        //        domainEvent.AggregateEvent.AdminRights,
        //        domainEvent.AggregateEvent.Rank));
        //}

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ChannelAggregate, ChannelId, ChannelCreatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var aggregateEvent = domainEvent.AggregateEvent;

        Id = domainEvent.AggregateIdentity.Value;
        ChannelId = aggregateEvent.ChannelId;
        CreatorId = aggregateEvent.CreatorId;
        Title = aggregateEvent.Title;
        Broadcast = aggregateEvent.Broadcast;
        MegaGroup = aggregateEvent.MegaGroup;
        AccessHash = aggregateEvent.AccessHash;
        About = aggregateEvent.About;
        GeoPoint = aggregateEvent.GeoPoint;
        Address = aggregateEvent.Address;
        Date = aggregateEvent.Date;
        ParticipantsCount = 1;
        Verified = false;
        Signatures = false;
        AdminList = new List<ChatAdmin>();
        TtlPeriod = aggregateEvent.TtlPeriod;
        PhotoId = aggregateEvent.PhotoId;
        Forum = aggregateEvent.Forum;
        ForumTabs = aggregateEvent.ForumTabs;

        AdminList = new List<ChatAdmin>
        {
            new (CreatorId,true,CreatorId,ChatAdminRights.GetCreatorRights(), string.Empty)
        };

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ChannelAggregate, ChannelId, ChannelDefaultBannedRightsEditedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        DefaultBannedRights = domainEvent.AggregateEvent.DefaultBannedRights;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ChannelAggregate, ChannelId, ChannelPhotoEditedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        //Photo = domainEvent.AggregateEvent.Photo;
        PhotoId = domainEvent.AggregateEvent.PhotoId;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<AntiSpamCompletionAggregate, AntiSpamCompletionId, AntiSpamCompletionCreatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        // Historical creation candidates can themselves have been deleted by another operation.
        // Only the resumable repair event is allowed to replace the top.
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<AntiSpamCompletionAggregate, AntiSpamCompletionId, AntiSpamCompletionTopRepairedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var repair = domainEvent.AggregateEvent;
        if (TopMessageId == repair.ExpectedTopMessageId)
            TopMessageId = repair.NewTopMessageId;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ChannelAggregate, ChannelId, ChannelTitleEditedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        Title = domainEvent.AggregateEvent.Title;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ChannelAggregate, ChannelId, ChannelUserNameChangedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        UserName = domainEvent.AggregateEvent.UserName;
        // Keeps the editable entry of the usernames vector in step; otherwise clearing the public
        // link left the old username active and the channel public.
        Usernames = UsernameListEditor.ChangeEditable(Usernames.ToUsernameItems(), UserName).ToUsernameInfos();
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ChannelAggregate, ChannelId, ChannelFakeHasSetEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        Fake = domainEvent.AggregateEvent.Fake;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ChannelAggregate, ChannelId, ChannelUsernamesChangedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        Usernames = domainEvent.AggregateEvent.Usernames.ToUsernameInfos();
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ChannelAggregate, ChannelId, IncrementParticipantCountEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        //ParticipantsCount++;
        ParticipantsCount = domainEvent.AggregateEvent.NewParticipantCount;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ChannelAggregate, ChannelId, SetChannelPtsEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        Pts = domainEvent.AggregateEvent.Pts;
        TopMessageId = domainEvent.AggregateEvent.MessageId;
        LastSenderPeerId = domainEvent.AggregateEvent.SenderPeerId;
        LastSendDate = domainEvent.AggregateEvent.Date;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ChannelAggregate, ChannelId, SlowModeChangedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        SlowModeEnabled = domainEvent.AggregateEvent.Seconds > 0;
        return Task.CompletedTask;
    }

    //public Task ApplyAsync(IReadModelContext context,
    //    IDomainEvent<ChannelAggregate, ChannelId, StartSendChannelMessageEvent> domainEvent,
    //    CancellationToken cancellationToken)
    //{
    //    //TopMessageBoxId = domainEvent.AggregateEvent.MessageBoxId;
    //    TopMessageId = domainEvent.AggregateEvent.MessageId;

    //    // LastSendDate = DateTime.UtcNow.ToTimestamp();
    //    LastSendDate = domainEvent.AggregateEvent.Date;
    //    LastSenderPeerId = domainEvent.AggregateEvent.SenderPeerId;
    //    return Task.CompletedTask;
    //}

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ChannelMemberAggregate, ChannelMemberId, ChannelMemberBannedRightsChangedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        if (domainEvent.AggregateEvent.BannedRights.ViewMessages)
        {
            //ParticipantsCount--;
            if (domainEvent.AggregateEvent.IsBot)
            {
                Bots.Remove(domainEvent.AggregateEvent.MemberUserId);
            }
        }
        else if (domainEvent.AggregateEvent.RemovedFromKicked)
        {
            ParticipantsCount++;
            if (domainEvent.AggregateEvent.IsBot)
            {
                Bots.Add(domainEvent.AggregateEvent.MemberUserId);
            }
        }

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ChannelMemberAggregate, ChannelMemberId, ChannelMemberLeftEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        ParticipantsCount--;
        if (domainEvent.AggregateEvent.IsBot)
        {
            Bots.Remove(domainEvent.AggregateEvent.MemberUserId);
        }
        return Task.CompletedTask;
    }

    //public Task ApplyAsync(IReadModelContext context,
    //    IDomainEvent<ChannelAggregate, ChannelId, CheckChannelStateCompletedEvent> domainEvent,
    //    CancellationToken cancellationToken)
    //{
    //    TopMessageId = domainEvent.AggregateEvent.MessageId;
    //    LastSendDate = domainEvent.AggregateEvent.Date;
    //    LastSenderPeerId = domainEvent.AggregateEvent.SenderPeerId;
    //    return Task.CompletedTask;
    //}
    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<ChannelAggregate, ChannelId, DiscussionGroupUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        LinkedChatId = domainEvent.AggregateEvent.GroupChannelId;
        HasLink = domainEvent.AggregateEvent.GroupChannelId.HasValue;

        return Task.CompletedTask;
    }

    //public Task ApplyAsync(IReadModelContext context,
    //    IDomainEvent<ChannelMemberAggregate, ChannelMemberId, ChannelMemberJoinedEvent> domainEvent,
    //    CancellationToken cancellationToken)
    //{
    //    if (domainEvent.AggregateEvent.IsRejoin)
    //    {
    //        ParticipantsCount++;
    //    }

    //    if (domainEvent.AggregateEvent.IsBot)
    //    {
    //        Bots.Add(domainEvent.AggregateEvent.MemberUserId);
    //    }
    //    return Task.CompletedTask;
    //}

    //public Task ApplyAsync(IReadModelContext context,
    //    IDomainEvent<ChannelAggregate, ChannelId, ChannelAvailableReactionsChangedEvent> domainEvent,
    //    CancellationToken cancellationToken)
    //{
    //    ReactionType= domainEvent.AggregateEvent.ReactionType;
    //    AllowCustomReaction = domainEvent.AggregateEvent.AllowCustom;
    //    AvailableReactions= domainEvent.AggregateEvent.AvailableReactions;
    //    return Task.CompletedTask;
    //}


    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelNoForwardsChangedEvent> domainEvent, CancellationToken cancellationToken)
    {
        NoForwards = domainEvent.AggregateEvent.Enabled;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelSignatureChangedEvent> domainEvent, CancellationToken cancellationToken)
    {
        Signatures = domainEvent.AggregateEvent.SignatureEnabled;
        SignatureProfiles = domainEvent.AggregateEvent.ProfilesEnabled;

        return Task.CompletedTask;
    }
    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelEmojiStatusUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        EmojiStatus = domainEvent.AggregateEvent.EmojiStatus;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelColorUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        if (domainEvent.AggregateEvent.ForProfile)
        {
            ProfileColor = domainEvent.AggregateEvent.Color;
        }
        else
        {
            Color = domainEvent.AggregateEvent.Color;
        }
        BackgroundEmojiId = domainEvent.AggregateEvent.BackgroundEmojiId;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, LinkedChannelChangedEvent> domainEvent, CancellationToken cancellationToken)
    {
        LinkedChatId = domainEvent.AggregateEvent.LinkedChannelId;
        HasLink = domainEvent.AggregateEvent.LinkedChannelId.HasValue;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<DeleteChannelMessagesSaga, DeleteChannelMessagesSagaId, DeleteChannelMessagesCompletedSagaEvent> domainEvent, CancellationToken cancellationToken)
    {
        TopMessageId = domainEvent.AggregateEvent.NewTopMessageId;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<DeleteChannelMessagesSaga, DeleteChannelMessagesSagaId, DeleteChannelHistoryCompletedSagaEvent> domainEvent, CancellationToken cancellationToken)
    {
        if (domainEvent.AggregateEvent.NewTopMessageId != 0)
        {
            TopMessageId = domainEvent.AggregateEvent.NewTopMessageId;
        }

        return Task.CompletedTask;
    }
    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelDeletedEvent> domainEvent, CancellationToken cancellationToken)
    {
        IsDeleted = true;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelMemberAggregate, ChannelMemberId, ChannelMemberCreatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        if (domainEvent.AggregateEvent.IsBot)
        {
            Bots.Add(domainEvent.AggregateEvent.UserId);
        }

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelParticipantCountChangedEvent> domainEvent, CancellationToken cancellationToken)
    {
        ParticipantsCount = domainEvent.AggregateEvent.NewParticipantCount;

        return Task.CompletedTask;
    }
    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelTopMessageIdUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        TopMessageId = domainEvent.AggregateEvent.TopMessageId;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, PreHistoryHiddenChangedEvent> domainEvent, CancellationToken cancellationToken)
    {
        HiddenPreHistory = domainEvent.AggregateEvent.Hidden;

        return Task.CompletedTask;
    }
    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelParticipantsHiddenUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        ParticipantsHidden = domainEvent.AggregateEvent.Enabled;

        return Task.CompletedTask;
    }
    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelAutotranslationUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        Autotranslation = domainEvent.AggregateEvent.Enabled;

        return Task.CompletedTask;
    }
    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelAvailableReactionsChangedEvent> domainEvent, CancellationToken cancellationToken)
    {
        PaidReactionsEnabled = domainEvent.AggregateEvent.PaidEnabled;

        return Task.CompletedTask;
    }
    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelJoinRequestUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        JoinRequest = domainEvent.AggregateEvent.Enabled;
        GuardBotId = domainEvent.AggregateEvent.GuardBotId;
        ApplyToInvites = domainEvent.AggregateEvent.ApplyToInvites;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<DeleteReplyMessagesSaga, DeleteReplyMessagesSagaId, DeleteReplyMessagesCompletedSagaEvent> domainEvent, CancellationToken cancellationToken)
    {
        TopMessageId = domainEvent.AggregateEvent.NewTopMessageId;

        return Task.CompletedTask;
    }
    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelAdminRemovedEvent> domainEvent, CancellationToken cancellationToken)
    {
        AdminList = domainEvent.AggregateEvent.AdminList;

        return Task.CompletedTask;
    }
    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, MonoforumEnabledEvent> domainEvent, CancellationToken cancellationToken)
    {
        IsMonoforum = domainEvent.AggregateEvent.IsMonoforum;
        BroadcastMessagesAllowed = domainEvent.AggregateEvent.BroadcastMessagesAllowed;
        LinkedMonoforumId = domainEvent.AggregateEvent.LinkedMonoforumId;
        SendPaidMessagesStars = domainEvent.AggregateEvent.SendPaidMessagesStars;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelBoostLevelUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        Level = domainEvent.AggregateEvent.Level > 0 ? domainEvent.AggregateEvent.Level : null;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelBoostsToUnblockRestrictionsUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        BoostsToUnblockRestrictions = domainEvent.AggregateEvent.Boosts;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelEmojiStickersUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        EmojiStickerSetId = domainEvent.AggregateEvent.StickerSetId;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelSponsoredMessagesRestrictedEvent> domainEvent, CancellationToken cancellationToken)
    {
        RestrictedSponsored = domainEvent.AggregateEvent.Restricted;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelLocationEditedEvent> domainEvent, CancellationToken cancellationToken)
    {
        GeoPoint = domainEvent.AggregateEvent.GeoPoint;
        Address = domainEvent.AggregateEvent.Address;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelMainProfileTabUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        MainProfileTab = domainEvent.AggregateEvent.MainProfileTab;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelCreatorChangedEvent> domainEvent, CancellationToken cancellationToken)
    {
        var e = domainEvent.AggregateEvent;
        var oldAdmin = AdminList.FirstOrDefault(p => p.UserId == e.OldCreatorUserId);
        var existingNewAdmin = AdminList.FirstOrDefault(p => p.UserId == e.NewCreatorUserId);
        var oldRank = oldAdmin?.Rank ?? string.Empty;
        var newRank = !string.IsNullOrEmpty(e.NewCreatorRank)
            ? e.NewCreatorRank
            : existingNewAdmin?.Rank ?? string.Empty;

        CreatorId = e.NewCreatorUserId;

        var oldRights = ChatAdminRights.GetCreatorRights();
        if (oldAdmin != null)
        {
            oldRights.Anonymous = oldAdmin.AdminRights.Anonymous;
        }

        var newRights = ChatAdminRights.GetCreatorRights();
        if (existingNewAdmin != null)
        {
            newRights.Anonymous = existingNewAdmin.AdminRights.Anonymous;
        }

        AdminList.RemoveAll(p => p.UserId == e.OldCreatorUserId || p.UserId == e.NewCreatorUserId);
        AdminList.Add(new ChatAdmin(e.NewCreatorUserId, true, e.OldCreatorUserId, oldRights, oldRank));
        AdminList.Add(new ChatAdmin(e.NewCreatorUserId, true, e.NewCreatorUserId, newRights, newRank));

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelStickerSetUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        StickerSetId = domainEvent.AggregateEvent.StickerSetId;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelConvertedToGigagroupEvent> domainEvent, CancellationToken cancellationToken)
    {
        Gigagroup = true;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelForumToggledEvent> domainEvent, CancellationToken cancellationToken)
    {
        Forum = domainEvent.AggregateEvent.Enabled;
        ForumTabs = domainEvent.AggregateEvent.ForumTabs;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelJoinToSendUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        JoinToSend = domainEvent.AggregateEvent.Enabled;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<ChannelAggregate, ChannelId, ChannelTtlPeriodUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        TtlPeriod = domainEvent.AggregateEvent.TtlPeriod > 0 ? domainEvent.AggregateEvent.TtlPeriod : null;
        return Task.CompletedTask;
    }
}
