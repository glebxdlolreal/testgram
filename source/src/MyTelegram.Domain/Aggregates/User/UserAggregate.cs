namespace MyTelegram.Domain.Aggregates.User;

[EnableAutoGeneration]
public class UserAggregate : MyInMemorySnapshotAggregateRoot<UserAggregate, UserId, UserSnapshot>
{
    private readonly UserState _state = new();
    private readonly int AccountDefaultTtl = 365;

    public UserAggregate(UserId id) : base(id, SnapshotEveryFewVersionsStrategy.Default)
    {
        Register(_state);
    }


    public void UpdateAbout(string? about)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new UserAboutUpdatedEvent(_state.UserId, about));
    }

    public void UpdateFirstName(string firstName)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new UserFirstNameUpdatedEvent(_state.UserId, firstName));
    }

    public void UpdateBirthday(Birthday? birthday, long excludePermAuthKeyId = 0)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new BirthdayUpdatedEvent(birthday, _state.UserId, excludePermAuthKeyId));
    }
    /// <summary>
    /// The <a href="https://corefork.telegram.org/api/business">Telegram Business</a> profile settings.
    /// The aggregate does not need them for any decision, so they live in the read model only; a null
    /// value removes the setting.
    /// </summary>
    public void UpdateBusinessWorkHours(BusinessWorkHoursItem? workHours)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new BusinessWorkHoursUpdatedEvent(_state.UserId, workHours));
    }

    public void UpdateBusinessLocation(BusinessLocationItem? location)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new BusinessLocationUpdatedEvent(_state.UserId, location));
    }

    public void UpdateBusinessGreetingMessage(BusinessGreetingItem? greetingMessage)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new BusinessGreetingMessageUpdatedEvent(_state.UserId, greetingMessage));
    }

    public void UpdateBusinessAwayMessage(BusinessAwayItem? awayMessage)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new BusinessAwayMessageUpdatedEvent(_state.UserId, awayMessage));
    }

    public void UpdateBusinessIntro(BusinessIntroItem? intro)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new BusinessIntroUpdatedEvent(_state.UserId, intro));
    }

    public void UpdatePersonalChannel(RequestInfo requestInfo, long? personalChannelId)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        var excludePermAuthKeyId = requestInfo.PermAuthKeyId;
        Emit(new PersonalChannelUpdatedEvent(_state.UserId, personalChannelId, excludePermAuthKeyId));
    }

    public void SetMainProfileTab(RequestInfo requestInfo, string? mainProfileTab)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new UserMainProfileTabUpdatedEvent(requestInfo, _state.UserId, mainProfileTab));
    }
    public void CheckUserStatus(RequestInfo requestInfo)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        CheckUserDeletionState();

        Emit(new CheckUserStatusCompletedEvent(
            requestInfo,
            _state.UserId,
            _state.AccessHash,
            _state.PhoneNumber,
            _state.FirstName,
            _state.LastName,
            _state.HasPassword));
    }

    public void CreateUser(RequestInfo requestInfo,
        long userId,
        long accessHash,
        string phoneNumber,
        string firstName,
        string? lastName = null,
        string? userName = null,
        bool bot = false,
        bool noJoinedNotifications = false
    )
    {
        Specs.AggregateIsNew.ThrowDomainErrorIfNotSatisfied(this);
        Specs.IsNotEmptyOrNull.ThrowDomainErrorIfNotSatisfied(firstName);

        var creationTime = DateTime.UtcNow;
        var accountTtl = AccountDefaultTtl;
        Emit(new UserCreatedEvent(requestInfo,
            userId,
            accessHash,
            phoneNumber,
            firstName,
            lastName,
            userName,
            bot,
            accountTtl,
            creationTime,
            noJoinedNotifications
        ));
    }

    /// <summary>
    /// Updates whether the user has a Two-Step Verification (2FA) password enabled.
    /// </summary>
    public void UpdateUserHasPassword(bool hasPassword)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new UserHasPasswordUpdatedEvent(_state.UserId, hasPassword));
    }

    /// <summary>
    /// Updates whether sensitive (NSFW) content viewing is enabled, via <c>account.setContentSettings</c>.
    /// </summary>
    public void UpdateUserSensitiveEnabled(RequestInfo requestInfo, bool sensitiveEnabled)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new UserSensitiveEnabledUpdatedEvent(requestInfo, _state.UserId, sensitiveEnabled));
    }

    /// <summary>
    /// Sets or clears the user's verified login email (separate from the 2FA recovery email).
    /// </summary>
    public void UpdateUserLoginEmail(string? email)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new UserLoginEmailUpdatedEvent(_state.UserId, email));
    }

    public void SetSupport(bool support)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new UserSupportHasSetEvent(support));
    }

    public void SetVerified(bool verified)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new UserVerifiedHasSetEvent(verified));
    }

    public void UpdateColor(RequestInfo requestInfo, PeerColor? color, bool forProfile)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new UserColorUpdatedEvent(requestInfo, _state.UserId, color, forProfile));
    }

    /// <summary>
    /// Sets the user's <a href="https://corefork.telegram.org/api/emoji-status">emoji status</a>, via
    /// <c>account.updateEmojiStatus</c> or <c>bots.updateUserEmojiStatus</c>. A null
    /// <paramref name="emojiStatus"/> clears it (<c>emojiStatusEmpty</c>).
    /// </summary>
    public void UpdateEmojiStatus(RequestInfo requestInfo, EmojiStatus? emojiStatus)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new UserEmojiStatusUpdatedEvent(requestInfo, _state.UserId, emojiStatus));
    }

    /// <summary>
    /// Clears the recently used emoji statuses, via <c>account.clearRecentEmojiStatuses</c>.
    /// </summary>
    public void ClearRecentEmojiStatuses(RequestInfo requestInfo)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new UserRecentEmojiStatusesClearedEvent(requestInfo, _state.UserId));
    }

    /// <summary>
    /// Replaces the <a href="https://corefork.telegram.org/api/fragment">usernames vector</a>
    /// (<c>account|bots.toggleUsername</c>, <c>account|bots.reorderUsernames</c>, attaching or
    /// detaching a Fragment collectible). The caller validates the edit with
    /// <see cref="UsernameListEditor"/>; <paramref name="oldUsernames"/> is the list it edited.
    /// </summary>
    public void SetUsernames(RequestInfo requestInfo, List<UsernameItem> usernames, List<UsernameItem>? oldUsernames)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        // Reject concurrent edits made against a lagging read model, including alias limit races.
        if (_state.IsBot && _state.Usernames != null && oldUsernames != null &&
            !_state.Usernames.SequenceEqual(oldUsernames))
            RpcErrors.RpcErrors400.UsernameNotModified.ThrowRpcError();
        Emit(new UserUsernamesChangedEvent(requestInfo, _state.UserId, usernames, oldUsernames));
    }

    public void UpdateGlobalPrivacySettings(RequestInfo requestInfo, GlobalPrivacySettings globalPrivacySettings)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new UserGlobalPrivacySettingsChangedEvent(requestInfo, globalPrivacySettings));
    }

    /// <summary>
    /// Account self-destruction period in days, set via <c>account.setAccountTTL</c>.
    /// </summary>
    public void UpdateAccountTtl(RequestInfo requestInfo, int accountTtl)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new UserAccountTtlUpdatedEvent(requestInfo, _state.UserId, accountTtl));
    }

    /// <summary>
    /// Whether to notify the user when one of their contacts signs up, set via
    /// <c>account.setContactSignUpNotification</c>.
    /// </summary>
    public void UpdateContactSignUpNotification(RequestInfo requestInfo, bool showContactSignUpNotification)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new UserContactSignUpNotificationUpdatedEvent(requestInfo, _state.UserId, showContactSignUpNotification));
    }

    internal void AttachHistory(int expectedVersion, DeletedProfileHistory history)
    {
        if (IsNew || Version != expectedVersion || !_state.IsDeleted || _state.IsBot || _state.Support ||
            _state.HasPassword || !string.IsNullOrEmpty(_state.PhoneNumber) || _state.HistoryAttached ||
            history.UserId != _state.UserId || !Id.Equals(UserId.Create(history.UserId)) || history.Deletion <= 0)
            throw new InvalidOperationException("Deleted profile no longer matches the reviewed history");

        Emit(new DeletedProfileHistoryAttachedEvent(history));
    }

    internal void ReactivateDeletedProfile(long userId, string operatorId)
    {
        var (deletion, version) = ReactivateDeletedProfileCommand.Target(userId);
        if (IsNew || Version != version || !Id.Equals(UserId.Create(userId)) || _state.UserId != userId ||
            !_state.IsDeleted || _state.IsBot || _state.Support || _state.HasPassword ||
            !string.IsNullOrEmpty(_state.PhoneNumber) || !string.IsNullOrEmpty(_state.Email) ||
            _state.PendingProfile?.Deletion != deletion || _state.PendingProfile.UserId != userId ||
            string.IsNullOrWhiteSpace(_state.PendingProfile.FirstName) || string.IsNullOrWhiteSpace(operatorId))
            throw new InvalidOperationException("Profile is not eligible for incident reactivation");

        Emit(new DeletedProfileReactivatedEvent(userId, deletion, operatorId));
    }

    internal void RestoreVerifiedPhone(long userId, string phone, long proofEvent, long expires)
    {
        var (deletion, version) = ReactivateDeletedProfileCommand.Target(userId);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (IsNew || Version != version + 1 || _state.UserId != userId || !Id.Equals(UserId.Create(userId)) ||
            !_state.HistoryAttached || _state.IsDeleted || _state.IsBot || _state.Support || _state.HasPassword ||
            !string.IsNullOrEmpty(_state.Email) || !string.IsNullOrEmpty(_state.PhoneNumber) ||
            proofEvent <= deletion || expires <= now || expires > now + 600 ||
            string.IsNullOrEmpty(phone) || phone.Length is < 5 or > 15 || !phone.All(char.IsAsciiDigit))
            throw new InvalidOperationException("Profile or phone proof no longer eligible");

        ChangePhoneNumber(phone);
    }

    internal void RestoreAccountProfile(RequestInfo request, int expectedVersion,
        IncidentProfile before, IncidentProfile after)
    {
        if (IsNew || Version != expectedVersion || _state.IsDeleted || _state.IsBot || _state.Support ||
            request.RequestId == Guid.Empty || request.UserId <= 0 || request.UserId != _state.UserId ||
            !Id.Equals(UserId.Create(request.UserId)) ||
            before != new IncidentProfile(_state.FirstName, _state.LastName ?? "", _state.About ?? "") ||
            before == after || string.IsNullOrWhiteSpace(after.FirstName) ||
            after.LastName == null || after.About == null)
        {
            throw new InvalidOperationException("Profile no longer matches the reviewed recovery plan");
        }

        UpdateProfile(request, after.FirstName, after.LastName, after.About);
    }

    public void UpdateProfile(RequestInfo requestInfo,
        string? firstName,
        string? lastName,
        string? about)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);

        // Optional TL fields in account.updateProfile mean "leave unchanged" when omitted (null);
        // an explicit empty string clears last_name/about.
        var previousFirstName = _state.FirstName;
        var previousLastName = _state.LastName;
        var previousAbout = _state.About;

        firstName ??= previousFirstName;
        lastName = lastName == null
            ? previousLastName
            : (lastName.Length == 0 ? null : lastName);
        var resolvedAbout = about == null
            ? previousAbout
            : (about.Length == 0 ? null : about);

        var nameChanged = !string.Equals(previousFirstName, firstName, StringComparison.Ordinal) ||
                          !string.Equals(previousLastName ?? string.Empty, lastName ?? string.Empty, StringComparison.Ordinal);
        var aboutChanged = about != null &&
                           !string.Equals(previousAbout ?? string.Empty, resolvedAbout ?? string.Empty, StringComparison.Ordinal);

        Emit(new UserProfileUpdatedEvent(requestInfo,
            _state.UserId,
            firstName,
            lastName,
            about,
            nameChanged,
            aboutChanged));
    }

    public void UpdateProfilePhoto(RequestInfo requestInfo,
            long? photoId,
            bool fallback)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        var date = DateTime.UtcNow.ToTimestamp();
        Emit(new UserProfilePhotoChangedEvent(requestInfo,
            _state.UserId,
            photoId,
            fallback,
            _state.IsBot,
            date
            ));
    }

    public void UpdateUserName2(RequestInfo requestInfo,
        string userName)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        var userItem = new UserItem(_state.UserId,
                _state.AccessHash,
                _state.PhoneNumber,
                _state.FirstName,
                _state.LastName,
                userName);
        var date = DateTime.UtcNow.ToTimestamp();
        var oldUserName = _state.UserName;
        Emit(new UserNameUpdatedEvent(requestInfo,
            userItem,
            oldUserName,
            date)
            );
    }

    /// <summary>
    /// Deletes the account, via <c>account.deleteAccount</c> or the account self-destruction timer,
    /// see <a href="https://corefork.telegram.org/api/account-deletion">account deletion</a>.
    /// The profile is wiped and the user is flagged as deleted; messages the user sent to other
    /// chats stay where they are, exactly like on the official server, and render as
    /// <c>Deleted Account</c>.
    /// </summary>
    public void DeleteAccount(RequestInfo requestInfo, string reason, long date)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);

        // The deletion sweeper can pick the same account up twice (a claim expiring while the
        // first pass is still running), and the client may retry account.deleteAccount. Emitting
        // a second event would wipe an already-wiped profile and re-notify every reader.
        if (_state.IsDeleted)
        {
            return;
        }

        Emit(new UserDeletedEvent(requestInfo,
            _state.UserId,
            _state.UserName,
            _state.PhoneNumber,
            reason,
            date));
    }

    public void UpdateUserPremiumStatus(bool premium)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new UserPremiumStatusChangedEvent(_state.UserId, _state.PhoneNumber, premium));
    }

    public void ChangePhoneNumber(string phoneNumber)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        CheckUserDeletionState();
        var oldPhoneNumber = _state.PhoneNumber;
        Emit(new UserPhoneNumberChangedEvent(_state.UserId, oldPhoneNumber, phoneNumber));
    }
    public void UploadProfilePhoto(RequestInfo requestInfo,
        long photoId,
        bool fallback,
        IVideoSize? videoEmojiMarkup
        )
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        var date = DateTime.UtcNow.ToTimestamp();
        var userId = _state.UserId;
        Emit(new UserProfilePhotoUploadedEvent(requestInfo,
            photoId,
            fallback,
            videoEmojiMarkup,
            date,
            userId
            /*, hasVideo, videoStartTs*/));
    }

    protected override Task<UserSnapshot> CreateSnapshotAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(new UserSnapshot(_state.UserId,
            _state.IsOnline,
            _state.AccessHash,
            _state.FirstName,
            _state.LastName,
            _state.PhoneNumber,
            _state.UserName,
            _state.HasPassword,
            _state.Photo,
            _state.IsBot,
            _state.IsDeleted,
            _state.EmojiStatusDocumentId,
            _state.EmojiStatusValidUntil,
            _state.RecentEmojiStatus.ToList(),
            _state.PhotoId,
            _state.FallbackPhotoId,
            _state.Color,
            _state.ProfileColor,
            _state.GlobalPrivacySettings,
            _state.Premium,
            _state.PersonalChannelId,
            _state.Birthday,
            _state.ProfilePhotoUpdateDate,
            _state.UserNameUpdateDate,
            _state.Verified,
            _state.EmojiStatusCollectibleId,
            _state.About,
            _state.MainProfileTab,
            _state.SensitiveEnabled,
            _state.Email,
            _state.Support,
            _state.HistoryAttached,
            _state.PendingProfile,
            _state.Usernames
        ));
    }

    protected override Task LoadSnapshotAsync(UserSnapshot snapshot,
        ISnapshotMetadata metadata,
        CancellationToken cancellationToken)
    {
        _state.LoadFromSnapshot(snapshot);
        return Task.CompletedTask;
    }

    private void CheckUserDeletionState()
    {
        if (_state.IsDeleted)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }
    }
}
