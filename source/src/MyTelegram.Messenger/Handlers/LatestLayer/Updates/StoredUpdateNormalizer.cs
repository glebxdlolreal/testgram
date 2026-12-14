using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Updates;

/// <summary>
/// Restores viewer-specific channel confirmations and repairs updates stored by older builds.
/// pollAnswerVoters carries voters and recent_voters under the same flag bit, but polls stored
/// before recent voters were tracked keep only voters, so serializing them for
/// updates.getDifference throws and the whole difference is never sent.
/// </summary>
internal static class StoredUpdateNormalizer
{
    // A channel row is shared with every member. Restore the sender's view only after
    // filtering, so an excluded message cannot leave a stray random_id acknowledgement.
    public static void RestoreChannelSends(long userId, IEnumerable<IUpdatesReadModel> rows, List<IUpdate> updates)
    {
        var pending = new Dictionary<(long ChannelId, int Id), long>();
        foreach (var row in rows)
        {
            if (row.ChannelSend is { RandomId: not 0 } send && send.UserId == userId &&
                row.MessageId is int id && row.UpdatesType == UpdatesType.Updates)
                pending[(row.OwnerPeerId, id)] = send.RandomId;
        }

        if (pending.Count == 0)
            return;

        var confirmations = new List<IUpdate>();
        for (var i = 0; i < updates.Count; i++)
        {
            if (updates[i] is not TUpdateNewChannelMessage
                { Message: TMessage { PeerId: TPeerChannel peer } message } update ||
                !pending.Remove((peer.ChannelId, message.Id), out var randomId))
                continue;

            // Do not change the stored member copy or any live push that shares it.
            var outgoing = message.ToBytes().ToTObject<TMessage>()!;
            outgoing.Out = true;
            updates[i] = new TUpdateNewChannelMessage
            {
                Message = outgoing, Pts = update.Pts, PtsCount = update.PtsCount
            };
            confirmations.Add(new TUpdateMessageID { Id = message.Id, RandomId = randomId });
        }

        updates.InsertRange(0, confirmations);
    }

    public static IEnumerable<IUpdate> Normalize(IEnumerable<IUpdate> updates)
    {
        foreach (var update in updates)
        {
            if (update is TUpdateMessagePoll { Results: TPollResults { Results: { } results } })
            {
                foreach (var answer in results.OfType<TPollAnswerVoters>())
                {
                    if (answer.Voters.HasValue)
                    {
                        answer.RecentVoters ??= [];
                    }
                }
            }

            var message = ServiceMessage(update);
            if (message?.Action is TMessageActionStarGiftUnique gift)
                message.Action = gift.WithoutCooldowns();

            yield return update;
        }
    }

    public static Task RefreshCraftAsync(IMongoDatabase db, IEnumerable<IUpdate> updates) =>
        GiftMessageCraftAvailability.ApplyAsync(db, updates.Select(ServiceMessage).OfType<TMessageService>());

    private static TMessageService? ServiceMessage(IUpdate update) => update switch
        {
            TUpdateNewChannelMessage u => u.Message as TMessageService,
            TUpdateEditChannelMessage u => u.Message as TMessageService,
            TUpdateNewMessage u => u.Message as TMessageService,
            TUpdateEditMessage u => u.Message as TMessageService,
            _ => null
        };
}
