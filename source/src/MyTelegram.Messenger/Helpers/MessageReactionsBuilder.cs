namespace MyTelegram.Messenger.Helpers;

/// <summary>
/// Builds the current reactions of a stored message for one viewer.
/// See https://corefork.telegram.org/api/reactions
/// </summary>
internal static class MessageReactionsBuilder
{
    public static TMessageReactions Build(IMessageReadModel message, long userId, int readDate, bool isBroadcast,
        bool isSavedMessages)
    {
        var nonPaid = (message.RecentReactions2 ?? []).Where(r => r.Reaction is not TReactionPaid).ToList();
        var chosenOrders = nonPaid.Where(r => r.SenderUserId == userId)
            .Select((r, i) => (Id: r.Reaction.GetReactionKey(), Order: i))
            .GroupBy(x => x.Id)
            .ToDictionary(g => g.Key, g => g.First().Order);
        var counts = (message.Reactions ?? []).Select(r => (IReactionCount)new TReactionCount
        {
            Reaction = r.GetReaction(),
            Count = r.Count,
            ChosenOrder = chosenOrders.TryGetValue(r.GetReaction().GetReactionKey(), out var order) ? order : null
        }).ToList();

        // Paid reactions are surfaced through top_reactors only: listing them here would expose
        // the sender of a reaction they may have sent anonymously.
        var recent = isBroadcast ? [] : nonPaid.Select(r => (IMessagePeerReaction)new TMessagePeerReaction
        {
            PeerId = r.PeerId.ToPeer(),
            Date = r.Date,
            Big = r.Big,
            My = r.SenderUserId == userId,
            Unread = message.SenderUserId == userId && ReactionReadState.IsUnread(r, userId, readDate),
            Reaction = r.Reaction
        }).ToList();

        return new TMessageReactions
        {
            Results = new TVector<IReactionCount>(counts),
            RecentReactions = recent.Count > 0 ? new TVector<IMessagePeerReaction>(recent) : null,
            TopReactors = TopReactorsConverter.ToTl(message.TopReactors, userId),
            // Reactions on your own Saved Messages double as tags.
            ReactionsAsTags = isSavedMessages,
            CanSeeList = !isBroadcast
        };
    }
}
