namespace MyTelegram;

public record Draft
{
    public Draft(
        bool noWebpage,
        bool invertMedia,
        int? replyToMsgId,
        string message,
        int date,
        byte[]? entities = null,
        IList<IMessageEntity>? entities2 = null,
        IMessageMedia? media = null,
        int? topMsgId = null,
        long? effect = null,
        IInputMedia? media2 = null,
        IInputReplyTo? replyTo = null,
        ISuggestedPost? suggestedPost = null,
        Peer? savedPeerId = null,
        byte[]? richMessage = null,
        byte[]? aiStyle = null,
        bool styleOnly = false
    )
    {
        RichMessage = richMessage;
        AiStyle = aiStyle;
        StyleOnly = styleOnly;
        Message = message;
        NoWebpage = noWebpage;
        InvertMedia = invertMedia;
        ReplyToMsgId = replyToMsgId;
        Date = date;
        Entities = entities;
        Entities2 = entities2;
        Media = media;
        TopMsgId = topMsgId;
        Effect = effect;
        Media2 = media2;
        ReplyTo = replyTo;
        SuggestedPost = suggestedPost;
        SavedPeerId = savedPeerId;
    }

    public byte[]? RichMessage { get; init; }
    public byte[]? AiStyle { get; init; }
    public bool StyleOnly { get; init; }

    public static Draft ForStyle(byte[] style, int date) =>
        new(false, false, null, string.Empty, date, aiStyle: style, styleOnly: true);

    public string Message { get; init; }
    public bool NoWebpage { get; init; }
    public bool InvertMedia { get; }
    public int? ReplyToMsgId { get; init; }
    public int Date { get; init; }
    public byte[]? Entities { get; init; }
    public IList<IMessageEntity>? Entities2 { get; }

    /// <summary>
    /// Never written any more: a draft's media is echoed back to the clients as the
    /// <c>InputMedia</c> they sent (<see cref="Media2"/>), so there is nothing to save. Kept because
    /// drafts stored before that change carry the field.
    /// </summary>
    public IMessageMedia? Media { get; }

    /// <summary>
    /// The <a href="https://corefork.telegram.org/api/forum#forum-topics">forum topic</a> this draft
    /// belongs to, taken from <c>inputReplyToMessage.top_msg_id</c>. Null for a chat level draft.
    /// </summary>
    public int? TopMsgId { get; init; }
    public long? Effect { get; }
    public IInputMedia? Media2 { get; }
    public IInputReplyTo? ReplyTo { get; }
    public ISuggestedPost? SuggestedPost { get; }

    /// <summary>
    /// The <a href="https://corefork.telegram.org/api/monoforum">monoforum topic</a> this draft
    /// belongs to, taken from <c>monoforum_peer_id</c>. Null for a chat level draft.
    /// </summary>
    public Peer? SavedPeerId { get; init; }
}
