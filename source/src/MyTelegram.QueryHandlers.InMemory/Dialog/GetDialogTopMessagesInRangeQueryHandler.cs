namespace MyTelegram.QueryHandlers.InMemory.Dialog;

public class GetDialogTopMessagesInRangeQueryHandler(IQueryOnlyReadModelStore<MessageReadModel> store)
    : IQueryHandler<GetDialogTopMessagesInRangeQuery, DialogRangeResult>
{
    public async Task<DialogRangeResult> ExecuteQueryAsync(
        GetDialogTopMessagesInRangeQuery query,
        CancellationToken cancellationToken)
    {
        var maxMailboxMsg = await store.FirstOrDefaultAsync(
            p => p.OwnerPeerId == query.OwnerPeerId && !p.IsQuickReplyMessage,
            p => p.MessageId,
            new SortOptions<MessageReadModel>(p => p.MessageId, SortType.Descending),
            cancellationToken);

        Expression<Func<MessageReadModel, bool>> predicate =
            p => p.OwnerPeerId == query.OwnerPeerId &&
                 !p.IsQuickReplyMessage &&
                 p.ToPeerType != PeerType.Channel;
        predicate = predicate
            .WhereIf(query.MinId > 0, p => p.MessageId >= query.MinId)
            .WhereIf(query.MaxId > 0 && query.MaxId < int.MaxValue, p => p.MessageId <= query.MaxId);

        var pairs = await store.FindAsync(
            predicate,
            p => new { p.ToPeerType, p.ToPeerId, p.MessageId },
            cancellationToken: cancellationToken);

        var topByPeer = new Dictionary<(PeerType PeerType, long PeerId), int>();
        foreach (var item in pairs)
        {
            var key = (item.ToPeerType, item.ToPeerId);
            if (!topByPeer.TryGetValue(key, out var existing) || item.MessageId > existing)
            {
                topByPeer[key] = item.MessageId;
            }
        }

        return new DialogRangeResult(topByPeer, maxMailboxMsg);
    }
}
