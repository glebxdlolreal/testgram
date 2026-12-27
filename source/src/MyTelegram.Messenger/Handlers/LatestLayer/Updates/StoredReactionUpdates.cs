using MyTelegram.Messenger.Helpers;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Updates;

/// <summary>
/// updateMessageReactions carries no pts, so a difference can repeat one the client already received.
/// The stored copy keeps the unread flag from the moment of the reaction, and clients announce it as new.
/// Replace stored copies with one update per message that has the current reactions and read state.
/// </summary>
internal static class StoredReactionUpdates
{
    public static async Task RefreshAsync(IQueryProcessor queryProcessor, long userId, List<IUpdate> updates)
    {
        var latest = new Dictionary<string, (Peer Peer, TUpdateMessageReactions Update)>();
        foreach (var update in updates.OfType<TUpdateMessageReactions>())
        {
            var peer = ToPeer(update.Peer);
            latest[GetId(peer, userId, update.MsgId)] = (peer, update);
        }

        if (latest.Count == 0)
        {
            return;
        }

        var messages = (await queryProcessor.ProcessAsync(new GetMessagesByIdListQuery(latest.Keys.ToList())))
            .ToDictionary(m => MessageId.Create(m.OwnerPeerId, m.MessageId).Value);
        var dates = await queryProcessor.ProcessAsync(GetReactionReadDatesQuery.ForMessages(userId, messages.Values));

        var refreshed = new HashSet<TUpdateMessageReactions>(ReferenceEqualityComparer.Instance);
        foreach (var (id, (peer, update)) in latest)
        {
            if (!messages.TryGetValue(id, out var message))
            {
                continue;
            }

            update.Reactions = MessageReactionsBuilder.Build(message, userId, dates.GetDate(message), message.Post,
                SavedMessagesHelper.IsSavedMessagesPeer(peer, userId));
            refreshed.Add(update);
        }

        updates.RemoveAll(u => u is TUpdateMessageReactions reaction && !refreshed.Contains(reaction));
    }

    private static string GetId(Peer peer, long userId, int messageId) =>
        MessageId.Create(peer.PeerType == PeerType.Channel ? peer.PeerId : userId, messageId).Value;

    private static Peer ToPeer(IPeer peer) => peer switch
    {
        TPeerUser user => new Peer(PeerType.User, user.UserId),
        TPeerChat chat => new Peer(PeerType.Chat, chat.ChatId),
        TPeerChannel channel => new Peer(PeerType.Channel, channel.ChannelId),
        _ => throw new ArgumentOutOfRangeException(nameof(peer))
    };
}
