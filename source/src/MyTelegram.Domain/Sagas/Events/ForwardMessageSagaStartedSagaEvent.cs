namespace MyTelegram.Domain.Sagas.Events;

public class ForwardMessageSagaStartedSagaEvent(
    RequestInfo requestInfo,
    Peer fromPeer,
    Peer toPeer,
    IReadOnlyList<int> idList,
    IReadOnlyList<long> randomIdList,
    bool forwardFromLinkedChannel,
    bool post,
    int? ttlPeriod,
    Dictionary<long, string>? fromNames,
    Peer? sendAs,
    bool dropAuthor,
    bool dropMediaCaptions,
    bool noForwards,
    Dictionary<int, int>? sourceToNewMessageId = null,
    bool withMyScore = false,
    int? videoTimestamp = null,
    bool silent = false,
    int? topMsgId = null,
    long? effect = null,
    long? paidMessageStars = null,
    Dictionary<long, long>? groupIds = null
)
    : RequestAggregateEvent2<ForwardMessageSaga, ForwardMessageSagaId>(requestInfo)
{
    public RequestInfo RequestInfo { get; } = requestInfo;
    public Peer FromPeer { get; } = fromPeer;
    public IReadOnlyList<int> IdList { get; } = idList;
    public IReadOnlyList<long> RandomIdList { get; } = randomIdList;
    public bool ForwardFromLinkedChannel { get; } = forwardFromLinkedChannel;
    public bool Post { get; } = post;
    public int? TtlPeriod { get; } = ttlPeriod;
    public Dictionary<long, string>? FromNames { get; } = fromNames;
    public Peer ToPeer { get; } = toPeer;
    public Peer? SendAs { get; } = sendAs;
    public bool DropAuthor { get; } = dropAuthor;
    public bool DropMediaCaptions { get; } = dropMediaCaptions;
    public bool NoForwards { get; } = noForwards;
    public Dictionary<int, int>? SourceToNewMessageId { get; } = sourceToNewMessageId;
    public bool WithMyScore { get; } = withMyScore;
    public int? VideoTimestamp { get; } = videoTimestamp;
    public bool Silent { get; } = silent;
    public int? TopMsgId { get; } = topMsgId;
    public long? Effect { get; } = effect;
    public long? PaidMessageStars { get; } = paidMessageStars;
    public Dictionary<long, long>? GroupIds { get; } = groupIds;
}
