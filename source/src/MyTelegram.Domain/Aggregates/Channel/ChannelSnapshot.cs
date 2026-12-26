namespace MyTelegram.Domain.Aggregates.Channel;

public class ChannelSnapshot(
    bool broadcast,
    long channelId,
    long accessHash,
    string title,
    long creatorUid,
    long? photoId,
    bool preHistoryHidden,
    int maxMessageId,
    IReadOnlyList<long> botUidList,
    long latestNoneBotSenderPeerId,
    int latestNoneBotSenderMessageId,
    ChatBannedRights? defaultBannedRights,
    int slowModeSeconds,
    int lastSendDate,
    IReadOnlyList<ChatAdmin> adminList,
    int pinnedMsgId,
    byte[]? photo,
    long? linkedChannelId,
    string? userName,
    bool forum,
    bool forumTabs,
    int maxTopicId,
    int? ttlPeriod,
    long? migratedFromChatId,
    int? migratedMaxId,
    bool noForwards,
    bool isFirstChatInviteCreated,
    int? requestsPending,
    List<long>? recentRequesters,
    bool signatureEnabled,
    int participantCount,
    PeerColor? color,
    bool hasLink,
    bool isDeleted,
    long? wallPaperId,
    string? themeEmoticon,
    WallPaperSettings? wallPaperSettings,
    bool isGeoGroup,
    int topMessageId,
    long? stickerSetId,
    long? emojiStickerSetId,
    EmojiStatus? emojiStatus,
    bool participantsHidden,
    bool joinRequest,
    PeerColor? profileColor = null,
    bool autotranslation = false,
    bool antiSpam = false,
    int level = 0,
    int boostsToUnblockRestrictions = 0,
    bool restrictedSponsored = false,
    string? mainProfileTab = null,
    bool gigagroup = false,
    bool joinToSend = false,
    bool signatureProfilesEnabled = false,
    long? guardBotId = null,
    bool applyToInvites = false,
    ReactionType reactionType = ReactionType.ReactionNone,
    List<string>? availableReactions = null,
    bool allowCustomReaction = false,
    bool paidReactionsEnabled = false,
    int? reactionsLimit = null
)
    : ISnapshot
{
    //bool megaGroup,
    //long lastSenderPeerId,
    //MegaGroup = megaGroup;
    //LastSenderPeerId = lastSenderPeerId;

    //public long LastSenderPeerId { get; private set; }
    public IReadOnlyList<ChatAdmin> AdminList { get; } = adminList;
    public IReadOnlyList<long> BotUidList { get; } = botUidList;

    public bool Broadcast { get; } = broadcast;

    //public bool MegaGroup { get; }
    public long ChannelId { get; } = channelId;
    public long AccessHash { get; } = accessHash;
    public string Title { get; } = title;

    public long CreatorUid { get; } = creatorUid;
    public long? PhotoId { get; } = photoId;
    public ChatBannedRights? DefaultBannedRights { get; } = defaultBannedRights;

    public int LastSendDate { get; } = lastSendDate;
    public int LatestNoneBotSenderMessageId { get; } = latestNoneBotSenderMessageId;

    public long LatestNoneBotSenderPeerId { get; } = latestNoneBotSenderPeerId;
    public long? LinkedChannelId { get; } = linkedChannelId;
    public int MaxMessageId { get; } = maxMessageId;
    public byte[]? Photo { get; } = photo;
    public int PinnedMsgId { get; } = pinnedMsgId;
    public bool PreHistoryHidden { get; } = preHistoryHidden;
    public int SlowModeSeconds { get; } = slowModeSeconds;
    public string? UserName { get; } = userName;
    public bool Forum { get; } = forum;
    public bool ForumTabs { get; } = forumTabs;
    public int MaxTopicId { get; } = maxTopicId;
    public int? TtlPeriod { get; } = ttlPeriod;
    public long? MigratedFromChatId { get; } = migratedFromChatId;
    public int? MigratedMaxId { get; } = migratedMaxId;
    public bool NoForwards { get; } = noForwards;
    public bool IsFirstChatInviteCreated { get; } = isFirstChatInviteCreated;
    public int? RequestsPending { get; } = requestsPending;
    public List<long>? RecentRequesters { get; } = recentRequesters;
    public bool SignatureEnabled { get; } = signatureEnabled;
    public int ParticipantCount { get; } = participantCount;
    public PeerColor? Color { get; } = color;
    public bool HasLink { get; } = hasLink;
    public bool IsDeleted { get; } = isDeleted;
    public long? WallPaperId { get; } = wallPaperId;
    public string? ThemeEmoticon { get; } = themeEmoticon;
    public WallPaperSettings? WallPaperSettings { get; } = wallPaperSettings;
    public bool IsGeoGroup { get; } = isGeoGroup;
    public int TopMessageId { get; } = topMessageId;
    public long? StickerSetId { get; } = stickerSetId;
    public long? EmojiStickerSetId { get; } = emojiStickerSetId;
    public EmojiStatus? EmojiStatus { get; } = emojiStatus;
    public bool ParticipantsHidden { get; } = participantsHidden;
    public bool JoinRequest { get; } = joinRequest;
    public long? GuardBotId { get; } = guardBotId;
    public bool ApplyToInvites { get; } = applyToInvites;
    public PeerColor? ProfileColor { get; } = profileColor;

    /// <summary>
    /// Whether the channel autotranslates every post for all users. Defaults to false so a snapshot
    /// written before this field existed still loads.
    /// See https://corefork.telegram.org/api/translation#autotranslation-for-channels
    /// </summary>
    public bool Autotranslation { get; } = autotranslation;
    public bool AntiSpam { get; } = antiSpam;
    public int Level { get; } = level;
    public int BoostsToUnblockRestrictions { get; } = boostsToUnblockRestrictions;
    public bool RestrictedSponsored { get; } = restrictedSponsored;
    public string? MainProfileTab { get; } = mainProfileTab;
    public bool Gigagroup { get; } = gigagroup;
    public bool JoinToSend { get; } = joinToSend;
    public bool SignatureProfilesEnabled { get; } = signatureProfilesEnabled;
    public ReactionType ReactionType { get; } = reactionType;
    public List<string>? AvailableReactions { get; } = availableReactions;
    public bool AllowCustomReaction { get; } = allowCustomReaction;
    public bool PaidReactionsEnabled { get; } = paidReactionsEnabled;
    public int? ReactionsLimit { get; } = reactionsLimit;
}
