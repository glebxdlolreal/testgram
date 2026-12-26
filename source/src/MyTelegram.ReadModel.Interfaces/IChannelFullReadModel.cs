namespace MyTelegram.ReadModel.Interfaces;

public interface IChannelFullReadModel : IReadModel
{
    string? About { get; }
    int AdminsCount { get; }
    int? AvailableMinId { get; }
    int BannedCount { get; }
    bool CanSetLocation { get; }
    bool CanSetStickers { get; }
    bool CanSetUserName { get; } //= true;

    bool CanViewParticipants { get; } //= true;
    bool CanViewStats { get; }
    long ChannelId { get; }
    int? FolderId { get; }
    bool HiddenPreHistory { get; }
    string Id { get; }
    int KickedCount { get; }
    long? LinkedChatId { get; }
    long? MigratedFromChatId { get; }
    int? MigratedFromMaxId { get; }
    int OnlineCount { get; }
    int? PinnedMsgId { get; }

    List<int> PinnedMsgIdList { get; }
    int ReadInboxMaxId { get; set; }
    int ReadOutboxMaxId { get; set; }
    int? SlowModeNextSendDate { get; }
    int? SlowModeSeconds { get; }
    int UnreadCount { get; set; }
    string? UserName { get; }
    ReactionType ReactionType { get; }
    bool AllowCustomReaction { get; }
    int? ReactionsLimit { get; }
    List<string>? AvailableReactions { get; }
    bool AntiSpam { get; }
    int? TtlPeriod { get; }
    int? RequestsPending { get; }
    List<long>? RecentRequesters { get; }
    bool ParticipantsHidden { get; }
    string? MainProfileTab { get; }
    long? StickerSetId => null;
    long? StickerSetAccessHash => null;
    string? StickerSetTitle => null;
    string? StickerSetShortName => null;
    int StickerSetCount => 0;
    int StickerSetHash => 0;
}