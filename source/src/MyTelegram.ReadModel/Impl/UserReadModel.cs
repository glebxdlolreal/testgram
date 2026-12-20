using MyTelegram.Domain.Extensions;
using MyTelegram.Schema;

namespace MyTelegram.ReadModel.Impl;

public class UserReadModel : IUserReadModel,
    IAmReadModelFor<UserAggregate, UserId, UserCreatedEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserProfileUpdatedEvent>,
    IAmReadModelFor<MessageAggregate, MessageId, OutboxMessagePinnedUpdatedEvent>,
    IAmReadModelFor<MessageAggregate, MessageId, InboxMessagePinnedUpdatedEvent>,
    IAmReadModelFor<MessageAggregate, MessageId, MessagePinnedUpdatedEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserSupportHasSetEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserVerifiedHasSetEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserNameUpdatedEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserUsernamesChangedEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserProfilePhotoChangedEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserProfilePhotoUploadedEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserColorUpdatedEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserEmojiStatusUpdatedEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserRecentEmojiStatusesClearedEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserGlobalPrivacySettingsChangedEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserAccountTtlUpdatedEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserContactSignUpNotificationUpdatedEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserPremiumStatusChangedEvent>,
    IAmReadModelFor<UserAggregate, UserId, PersonalChannelUpdatedEvent>,
    IAmReadModelFor<UserAggregate, UserId, BirthdayUpdatedEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserAboutUpdatedEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserFirstNameUpdatedEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserDeletedEvent>,
    IAmReadModelFor<UserAggregate, UserId, DeletedProfileHistoryAttachedEvent>,
    IAmReadModelFor<UserAggregate, UserId, DeletedProfileReactivatedEvent>,
    IAmReadModelFor<UserAggregate, UserId, BusinessWorkHoursUpdatedEvent>,
    IAmReadModelFor<UserAggregate, UserId, BusinessLocationUpdatedEvent>,
    IAmReadModelFor<UserAggregate, UserId, BusinessGreetingMessageUpdatedEvent>,
    IAmReadModelFor<UserAggregate, UserId, BusinessAwayMessageUpdatedEvent>,
    IAmReadModelFor<UserAggregate, UserId, BusinessIntroUpdatedEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserMainProfileTabUpdatedEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserPhoneNumberChangedEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserHasPasswordUpdatedEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserSensitiveEnabledUpdatedEvent>,
    IAmReadModelFor<UserAggregate, UserId, UserLoginEmailUpdatedEvent>
{
    public virtual string? About { get; private set; }
    public virtual long AccessHash { get; private set; }
    public virtual int AccountTtl { get; private set; }
    public Birthday? Birthday { get; private set; }
    public virtual bool Bot { get; private set; }
    public int? BotActiveUsers { get; private set; }
    public bool BotHasMainApp { get; private set; }
    public int? BotInfoVersion { get; private set; }
    public PeerColor? Color { get; private set; }
    public DateTime? CreationTime { get; private set; }
    public string? Email { get; private set; }
    public long? EmojiStatusDocumentId { get; private set; }
    public int? EmojiStatusValidUntil { get; private set; }
    public long? EmojiStatusCollectibleId { get; private set; }
    public long? FallbackPhotoId { get; private set; }
    public virtual string FirstName { get; private set; } = null!;
    public GlobalPrivacySettings? GlobalPrivacySettings { get; private set; }
    public virtual bool HasPassword { get; private set; }
    public virtual string Id { get; set; } = null!;
    public virtual bool IsOnline { get; private set; }
    public virtual string? LastName { get; private set; }
    public virtual DateTime LastUpdateDate { get; private set; }
    public long? PersonalChannelId { get; private set; }
    public long? PersonalPhotoId { get; private set; }
    public virtual string PhoneNumber { get; private set; } = null!;
    public virtual int? PinnedMsgId { get; private set; }
    public virtual List<int> PinnedMsgIdList { get; protected set; } = [];
    public bool Premium { get; private set; }
    public PeerColor? ProfileColor { get; private set; }
    public virtual byte[]? ProfilePhoto { get; private set; }
    public long? ProfilePhotoId { get; private set; }
    public int? ProfilePhotoUpdateDate { get; private set; }
    public int? NameChangeDate { get; private set; }
    public List<long> RecentEmojiStatuses { get; private set; } = [];
    public virtual bool SensitiveCanChange { get; private set; }
    public virtual bool SensitiveEnabled { get; private set; }
    public virtual bool ShowContactSignUpNotification { get; private set; }
    public bool Fake { get; private set; }
    public bool Scam { get; private set; }
    public virtual bool Support { get; private set; }
    public virtual long UserId { get; set; }
    //public string UserId { get; private set; }
    public virtual string? UserName { get; private set; }

    public List<UsernameInfo>? Usernames { get; private set; }
    public int? UserNameUpdateDate { get; private set; }
    public bool? IsDeleted { get; set; }
    public DeletedProfileHistory? HistoricalProfile { get; private set; }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<UserAggregate, UserId, DeletedProfileHistoryAttachedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var history = domainEvent.AggregateEvent.History;
        if (IsDeleted != true || UserId != history.UserId || Id != domainEvent.AggregateIdentity.Value ||
            Bot || Support || HasPassword || !string.IsNullOrEmpty(PhoneNumber))
            throw new InvalidOperationException("History requires the matching deleted projection");
        HistoricalProfile = history;
        return Task.CompletedTask;
    }
    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<UserAggregate, UserId, DeletedProfileReactivatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var restored = domainEvent.AggregateEvent;
        if (IsDeleted != true || Id != domainEvent.AggregateIdentity.Value || UserId != restored.UserId ||
            HistoricalProfile?.Deletion != restored.Deletion || HistoricalProfile.UserId != UserId ||
            Bot || Support || HasPassword || !string.IsNullOrEmpty(PhoneNumber) || !string.IsNullOrEmpty(Email))
            throw new InvalidOperationException("Reactivation requires the matching deleted projection");

        FirstName = HistoricalProfile.FirstName;
        LastName = HistoricalProfile.LastName;
        NameChangeDate = HistoricalProfile.NameChangeDate;
        About = HistoricalProfile.About;
        LastUpdateDate = domainEvent.Timestamp.UtcDateTime;
        IsDeleted = false;
        return Task.CompletedTask;
    }

    public virtual bool Verified { get; private set; }

    //public int? Color { get; private set; }
    //public long? BackgroundEmojiId { get; private set; }
    public virtual long? Version { get; set; }

    public VideoSizeEmojiMarkup? VideoEmojiMarkup { get; private set; }

    // Business fields
    public BusinessWorkHoursItem? BusinessWorkHoursSettings { get; private set; }
    public BusinessLocationItem? BusinessLocationSettings { get; private set; }
    public BusinessGreetingItem? BusinessGreetingSettings { get; private set; }
    public BusinessAwayItem? BusinessAwaySettings { get; private set; }
    public BusinessIntroItem? BusinessIntroSettings { get; private set; }
    /// <summary>
    /// Written by @BotFather's business mode toggle. BotFather bots have no aggregate behind them (their read
    /// model is created directly), so there is no event for this flag.
    /// </summary>
    public bool BotBusiness { get; private set; }

    /// <summary>Written by @BotFather (/setjoingroups); like <see cref="BotBusiness"/> it has no event.</summary>
    public bool BotNochats { get; private set; }

    /// <summary>Written by @BotFather (/setinline); like <see cref="BotBusiness"/> it has no event.</summary>
    public string? BotInlinePlaceholder { get; private set; }

    /// <summary>Written by @BotFather (/setprivacy); like <see cref="BotBusiness"/> it has no event.</summary>
    public bool BotPrivacyMode { get; private set; }

    // Auto-delete default TTL (in seconds)
    public int? DefaultHistoryTTL { get; private set; }

    public string? MainProfileTab { get; private set; }

    public Task ApplyAsync(IReadModelContext context,
            IDomainEvent<MessageAggregate, MessageId, InboxMessagePinnedUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        if (domainEvent.AggregateEvent.ToPeer.PeerType == PeerType.User)
        {
            UpdatePinnedMsgId(domainEvent.AggregateEvent.MessageId, domainEvent.AggregateEvent.Pinned);
        }

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<MessageAggregate, MessageId, OutboxMessagePinnedUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        if (domainEvent.AggregateEvent.ToPeer.PeerType == PeerType.User)
        {
            UpdatePinnedMsgId(domainEvent.AggregateEvent.MessageId, domainEvent.AggregateEvent.Pinned);
        }

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<UserAggregate, UserId, UserCreatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        Id = domainEvent.AggregateIdentity.Value;
        UserId = domainEvent.AggregateEvent.UserId;
        PhoneNumber = domainEvent.AggregateEvent.PhoneNumber;
        FirstName = domainEvent.AggregateEvent.FirstName;
        LastName = domainEvent.AggregateEvent.LastName;
        AccessHash = domainEvent.AggregateEvent.AccessHash;
        LastUpdateDate = domainEvent.AggregateEvent.CreationTime;
        Bot = domainEvent.AggregateEvent.Bot;
        AccountTtl = domainEvent.AggregateEvent.AccountTtl;
        SensitiveCanChange = true;
        ShowContactSignUpNotification = !domainEvent.AggregateEvent.Bot;
        UserName = domainEvent.AggregateEvent.UserName;
        CreationTime = domainEvent.AggregateEvent.CreationTime;
        if (!string.IsNullOrEmpty(domainEvent.AggregateEvent.UserName))
        {
            UserNameUpdateDate = domainEvent.AggregateEvent.CreationTime.ToTimestamp();
        }

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<UserAggregate, UserId, UserNameUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        UserName = domainEvent.AggregateEvent.UserItem.UserName;
        // The editable entry of the usernames vector is the same username; leaving it behind made
        // everyone keep seeing the previous one once a collectible was attached.
        Usernames = UsernameListEditor.ChangeEditable(Usernames.ToUsernameItems(), UserName).ToUsernameInfos();
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<UserAggregate, UserId, UserUsernamesChangedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        Usernames = domainEvent.AggregateEvent.Usernames.ToUsernameInfos();
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<UserAggregate, UserId, UserProfilePhotoChangedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        if (domainEvent.AggregateEvent.Fallback)
        {
            FallbackPhotoId = domainEvent.AggregateEvent.PhotoId;
        }
        else
        {
            ProfilePhotoId = domainEvent.AggregateEvent.PhotoId;
            if (domainEvent.AggregateEvent.PhotoId.HasValue)
            {
                ProfilePhotoUpdateDate = domainEvent.AggregateEvent.Date;
            }
        }

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<UserAggregate, UserId, UserProfileUpdatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var nameChanged = !string.Equals(FirstName, domainEvent.AggregateEvent.FirstName, StringComparison.Ordinal) ||
                          !string.Equals(LastName ?? string.Empty, domainEvent.AggregateEvent.LastName ?? string.Empty, StringComparison.Ordinal);

        FirstName = domainEvent.AggregateEvent.FirstName;
        LastName = string.IsNullOrEmpty(domainEvent.AggregateEvent.LastName) ? null : domainEvent.AggregateEvent.LastName;
        if (nameChanged)
        {
            NameChangeDate = (int)domainEvent.Timestamp.ToUnixTimeSeconds();
        }

        if (domainEvent.AggregateEvent.About != null)
        {
            About = domainEvent.AggregateEvent.About.Length == 0 ? null : domainEvent.AggregateEvent.About;
        }

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<UserAggregate, UserId, UserSupportHasSetEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        Support = domainEvent.AggregateEvent.Support;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<UserAggregate, UserId, UserVerifiedHasSetEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        Verified = domainEvent.AggregateEvent.Verified;

        return Task.CompletedTask;
    }
    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, UserProfilePhotoUploadedEvent> domainEvent, CancellationToken cancellationToken)
    {
        if (domainEvent.AggregateEvent.Fallback)
        {
            FallbackPhotoId = domainEvent.AggregateEvent.PhotoId;
        }
        else
        {
            ProfilePhotoId = domainEvent.AggregateEvent.PhotoId;
            ProfilePhotoUpdateDate = domainEvent.AggregateEvent.Date;
        }

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, UserEmojiStatusUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        var emojiStatus = domainEvent.AggregateEvent.EmojiStatus;
        EmojiStatusDocumentId = emojiStatus?.DocumentId;
        EmojiStatusValidUntil = emojiStatus?.Until;
        EmojiStatusCollectibleId = emojiStatus?.CollectibleId;

        if (emojiStatus != null)
        {
            // Mirrors UserState: most recent first, no duplicates, capped at 10.
            RecentEmojiStatuses.RemoveAll(p => p == emojiStatus.DocumentId);
            RecentEmojiStatuses.Insert(0, emojiStatus.DocumentId);
            if (RecentEmojiStatuses.Count > UserState.MaxRecentEmojiStatuses)
            {
                RecentEmojiStatuses.RemoveRange(UserState.MaxRecentEmojiStatuses,
                    RecentEmojiStatuses.Count - UserState.MaxRecentEmojiStatuses);
            }
        }

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, UserRecentEmojiStatusesClearedEvent> domainEvent, CancellationToken cancellationToken)
    {
        RecentEmojiStatuses.Clear();

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, UserColorUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        if (domainEvent.AggregateEvent.ForProfile)
        {
            ProfileColor = domainEvent.AggregateEvent.Color;
        }
        else
        {
            Color = domainEvent.AggregateEvent.Color;
        }

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, UserGlobalPrivacySettingsChangedEvent> domainEvent, CancellationToken cancellationToken)
    {
        GlobalPrivacySettings = domainEvent.AggregateEvent.GlobalPrivacySettings;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, UserAccountTtlUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        AccountTtl = domainEvent.AggregateEvent.AccountTtl;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, UserContactSignUpNotificationUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        ShowContactSignUpNotification = domainEvent.AggregateEvent.ShowContactSignUpNotification;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, UserPremiumStatusChangedEvent> domainEvent, CancellationToken cancellationToken)
    {
        Premium = domainEvent.AggregateEvent.Premium;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, PersonalChannelUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        PersonalChannelId = domainEvent.AggregateEvent.PersonalChannelId;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, BusinessWorkHoursUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        BusinessWorkHoursSettings = domainEvent.AggregateEvent.WorkHours;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, BusinessLocationUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        BusinessLocationSettings = domainEvent.AggregateEvent.Location;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, BusinessGreetingMessageUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        BusinessGreetingSettings = domainEvent.AggregateEvent.GreetingMessage;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, BusinessAwayMessageUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        BusinessAwaySettings = domainEvent.AggregateEvent.AwayMessage;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, BusinessIntroUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        BusinessIntroSettings = domainEvent.AggregateEvent.Intro;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, BirthdayUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        Birthday = domainEvent.AggregateEvent.Birthday;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<MessageAggregate, MessageId, MessagePinnedUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        UpdatePinnedMsgId(domainEvent.AggregateEvent.MessageId, domainEvent.AggregateEvent.Pinned);

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, UserAboutUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        About = string.IsNullOrEmpty(domainEvent.AggregateEvent.About) ? null : domainEvent.AggregateEvent.About;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, UserMainProfileTabUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        MainProfileTab = domainEvent.AggregateEvent.MainProfileTab;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, UserPhoneNumberChangedEvent> domainEvent, CancellationToken cancellationToken)
    {
        PhoneNumber = domainEvent.AggregateEvent.PhoneNumber;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, UserHasPasswordUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        HasPassword = domainEvent.AggregateEvent.HasPassword;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, UserSensitiveEnabledUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        SensitiveEnabled = domainEvent.AggregateEvent.SensitiveEnabled;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, UserLoginEmailUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        Email = string.IsNullOrWhiteSpace(domainEvent.AggregateEvent.Email) ? null : domainEvent.AggregateEvent.Email;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, UserFirstNameUpdatedEvent> domainEvent, CancellationToken cancellationToken)
    {
        if (!string.Equals(FirstName, domainEvent.AggregateEvent.FirstName, StringComparison.Ordinal))
        {
            NameChangeDate = (int)domainEvent.Timestamp.ToUnixTimeSeconds();
        }
        FirstName = domainEvent.AggregateEvent.FirstName;

        return Task.CompletedTask;
    }

    /// <summary>
    /// Wipes the profile of a deleted account, see
    /// <a href="https://corefork.telegram.org/api/account-deletion">account deletion</a>.
    /// <c>UserConverterService</c> turns <see cref="IsDeleted"/> into <c>user.deleted</c>, which is
    /// what makes clients render the peer as <c>Deleted Account</c>.
    /// </summary>
    public Task ApplyAsync(IReadModelContext context, IDomainEvent<UserAggregate, UserId, UserDeletedEvent> domainEvent, CancellationToken cancellationToken)
    {
        IsDeleted = true;
        FirstName = string.Empty;
        LastName = null;
        UserName = null;
        Usernames = null;
        UserNameUpdateDate = null;
        PhoneNumber = string.Empty;
        About = null;
        Birthday = null;
        ProfilePhoto = null;
        ProfilePhotoId = null;
        PersonalPhotoId = null;
        FallbackPhotoId = null;
        ProfilePhotoUpdateDate = null;
        NameChangeDate = null;
        VideoEmojiMarkup = null;
        EmojiStatusDocumentId = null;
        EmojiStatusValidUntil = null;
        EmojiStatusCollectibleId = null;
        RecentEmojiStatuses.Clear();
        Color = null;
        ProfileColor = null;
        PersonalChannelId = null;
        HasPassword = false;
        Email = null;
        Premium = false;
        IsOnline = false;
        BusinessWorkHoursSettings = null;
        BusinessLocationSettings = null;
        BusinessGreetingSettings = null;
        BusinessAwaySettings = null;
        BusinessIntroSettings = null;
        MainProfileTab = null;
        LastUpdateDate = DateTime.UtcNow;

        return Task.CompletedTask;
    }

    private void UpdatePinnedMsgId(int messageId,
                                            bool pinned)
    {
        if (pinned)
        {
            PinnedMsgId = messageId;
            PinnedMsgIdList.Add(messageId);
        }
        else
        {
            PinnedMsgIdList.Remove(messageId);
            PinnedMsgId = PinnedMsgIdList.LastOrDefault();
        }
    }
}
