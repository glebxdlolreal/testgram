namespace MyTelegram.Queries;

public record GetReactionReadDatesQuery(long UserId, List<string> Keys, string? TopicPrefix = null)
    : IQuery<ReactionReadDates>
{
    public static GetReactionReadDatesQuery ForPeer(long userId, Peer peer, int? topMsgId = null, Peer? savedPeer = null,
        bool includeNested = false, int? messageId = null)
    {
        var key = ReactionReadState.GetKey(peer);
        if (includeNested)
        {
            return new(userId, [key], key + ":");
        }

        var scope = ReactionReadState.GetKey(peer, topMsgId, savedPeer);
        List<string> keys = scope == key ? [key] : [key, scope];
        if (messageId.HasValue)
        {
            keys.Add(ReactionReadState.GetMessageKey(peer, messageId.Value));
        }

        return new(userId, keys);
    }

    public static GetReactionReadDatesQuery ForMessages(long userId, IEnumerable<IMessageReadModel> messages)
    {
        var keys = new HashSet<string>();
        foreach (var msg in messages)
        {
            if (msg.SenderUserId != userId || msg.Post || msg.RecentReactions2 == null ||
                !msg.RecentReactions2.Any(r => r.SenderUserId != userId && r.Reaction is not TReactionPaid))
            {
                continue;
            }

            var peer = new Peer(msg.ToPeerType, msg.ToPeerId);
            keys.Add(ReactionReadState.GetKey(peer));
            keys.Add(ReactionReadState.GetKey(peer, msg.TopMsgId, msg.SavedPeerId));
            keys.Add(ReactionReadState.GetMessageKey(peer, msg.MessageId));
        }

        return new(userId, [.. keys]);
    }
}

public sealed class ReactionReadDates(IReadOnlyDictionary<string, int> dates)
{
    public static ReactionReadDates Empty { get; } = new(new Dictionary<string, int>());

    public int GetDate(IMessageReadModel message) =>
        GetDate(new Peer(message.ToPeerType, message.ToPeerId), message.TopMsgId, message.SavedPeerId, message.MessageId);

    public int GetDate(Peer peer, int? topMsgId = null, Peer? savedPeer = null, int? messageId = null)
    {
        var date = Math.Max(dates.GetValueOrDefault(ReactionReadState.GetKey(peer)),
            dates.GetValueOrDefault(ReactionReadState.GetKey(peer, topMsgId, savedPeer)));
        return messageId.HasValue
            ? Math.Max(date, dates.GetValueOrDefault(ReactionReadState.GetMessageKey(peer, messageId.Value)))
            : date;
    }

    public bool HasNestedReadsAfter(int date) => dates.Values.Any(value => value > date);
}

public record GetUnreadReactionMessageIdsQuery(
    long OwnerPeerId, long UserId, Peer Peer, int PreviousDate, int ReadAt, int? TopMsgId, Peer? SavedPeer)
    : IQuery<IReadOnlyCollection<int>>;
