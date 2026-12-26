namespace MyTelegram.Queries;

public record GetReactionReadDatesQuery(long UserId, List<string> Keys, string? TopicPrefix = null)
    : IQuery<ReactionReadDates>
{
    public static GetReactionReadDatesQuery ForPeer(long userId, Peer peer, int? topMsgId = null, Peer? savedPeer = null,
        bool includeTopics = false)
    {
        var key = ReactionReadState.GetKey(peer);
        if (includeTopics && peer.PeerType == PeerType.Channel)
        {
            return new(userId, [key], key + ":");
        }

        var scope = ReactionReadState.GetKey(peer, topMsgId, savedPeer);
        return new(userId, scope == key ? [key] : [key, scope]);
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
        }

        return new(userId, [.. keys]);
    }
}

public sealed class ReactionReadDates(IReadOnlyDictionary<string, int> dates)
{
    public static ReactionReadDates Empty { get; } = new(new Dictionary<string, int>());

    public int GetDate(IMessageReadModel message) =>
        GetDate(new Peer(message.ToPeerType, message.ToPeerId), message.TopMsgId, message.SavedPeerId);

    public int GetDate(Peer peer, int? topMsgId = null, Peer? savedPeer = null) =>
        Math.Max(dates.GetValueOrDefault(ReactionReadState.GetKey(peer)),
            dates.GetValueOrDefault(ReactionReadState.GetKey(peer, topMsgId, savedPeer)));

    public bool HasTopicReadsAfter(int date) => dates.Values.Any(value => value > date);
}

public record GetUnreadReactionMessageIdsQuery(
    long OwnerPeerId, long UserId, Peer Peer, int PreviousDate, int ReadAt, int? TopMsgId, Peer? SavedPeer)
    : IQuery<IReadOnlyCollection<int>>;
