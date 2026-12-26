namespace MyTelegram.Messenger.Services;

public class SearchInput : GetPagedListInput
{
    public MessageType MessageType { get; set; }
    public long OwnerPeerId { get; set; }
    public Peer Peer { get; set; } = default!;
    public MessageSearchMode SearchMode { get; set; }
    public string Q { get; set; } = default!;
    public long SelfUserId { get; set; }
    public List<long>? Tokens { get; set; }
    public long FilterSenderUserId { get; set; }
    public long FilterSenderChannelId { get; set; }
    public int RangeMinId { get; set; }
    public int RangeMaxId { get; set; }
    public Peer? SavedPeerId { get; set; }
    public int TopMsgId { get; set; }
    public bool GeneralTopic { get; init; }

    /// <summary>
    /// Message types matching the requested filter. See MessageFilterHelper - a filter maps to a
    /// set of types, not a single one.
    /// </summary>
    public List<MessageType>? MessageTypes { get; set; }

    /// <summary>
    /// inputMessagesFilterMyMentions: resolved from message entities after the query runs.
    /// </summary>
    public bool MyMentionsOnly { get; set; }

    public MessageActionType? MessageActionType { get; set; }
    public bool UrlOnly { get; set; }
    public bool RoundVideoOnly { get; set; }
    public bool RoundVoiceOnly { get; set; }
    public bool PhoneCallMissedOnly { get; set; }

    /// <summary>
    /// saved_reaction: only return saved messages tagged with these reactions. Only meaningful
    /// together with <see cref="SavedPeerId"/>.
    /// See https://corefork.telegram.org/api/saved-messages#tags
    /// </summary>
    public TVector<IReaction>? SavedReaction { get; set; }
}