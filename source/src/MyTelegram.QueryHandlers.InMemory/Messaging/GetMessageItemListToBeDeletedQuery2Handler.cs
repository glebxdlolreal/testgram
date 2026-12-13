namespace MyTelegram.QueryHandlers.InMemory.Messaging;

public class GetMessageItemListToBeDeletedQuery2Handler(IQueryOnlyReadModelStore<MessageReadModel> store)
    : IQueryHandler<GetMessageItemListToBeDeletedQuery2, IReadOnlyCollection<MessageItemToBeDeleted>>
{
    public async Task<IReadOnlyCollection<MessageItemToBeDeleted>> ExecuteQueryAsync(GetMessageItemListToBeDeletedQuery2 query, CancellationToken cancellationToken)
    {
        // Android uses int.MaxValue for an unbounded history. Never add one to the wire ID.
        var maxId = query.MaxId == 0 ? int.MaxValue : query.MaxId;
        var privateChat = query.PeerType == PeerType.User && query.OwnerPeerId != query.ToPeerId;
        Expression<Func<MessageReadModel, bool>> own = p => p.OwnerPeerId == query.OwnerPeerId &&
            p.ToPeerId == query.ToPeerId && !p.IsQuickReplyMessage && p.MessageId <= maxId &&
            p.Date >= query.MinDate && (query.MaxDate == 0 || p.Date <= query.MaxDate);
        Expression<Func<MessageReadModel, MessageItemToBeDeleted>> project =
            p => new MessageItemToBeDeleted(p.OwnerPeerId, p.MessageId, p.ToPeerType, p.ToPeerId);

        if (!query.Revoke || query.PeerType == PeerType.Self || query.OwnerPeerId == query.ToPeerId)
        {
            return await store.FindAsync(own, project, limit: query.Limit, cancellationToken: cancellationToken);
        }

        // Local deletion may already have removed either copy. Page the two histories independently.
        if (privateChat && maxId == int.MaxValue)
        {
            var mine = await store.FindAsync(own, project, limit: query.Limit, cancellationToken: cancellationToken);
            var theirs = await store.FindAsync(p => p.OwnerPeerId == query.ToPeerId &&
                p.ToPeerId == query.OwnerPeerId && p.ToPeerType == PeerType.User && !p.IsQuickReplyMessage &&
                p.Date >= query.MinDate && (query.MaxDate == 0 || p.Date <= query.MaxDate),
                project, limit: query.Limit, cancellationToken: cancellationToken);
            return [.. mine, .. theirs];
        }

        // A finite max_id belongs to the caller's numbering. Match the other copy by batch.
        var batchIds = await store.FindAsync(own, p => p.BatchId, limit: query.Limit, cancellationToken: cancellationToken);
        if (batchIds.Count == 0)
        {
            return [];
        }

        return await store.FindAsync(p => batchIds.Contains(p.BatchId) && !p.IsQuickReplyMessage &&
            (!privateChat || (p.OwnerPeerId == query.OwnerPeerId && p.ToPeerId == query.ToPeerId && p.MessageId <= maxId &&
                p.Date >= query.MinDate && (query.MaxDate == 0 || p.Date <= query.MaxDate)) ||
                (p.OwnerPeerId == query.ToPeerId && p.ToPeerId == query.OwnerPeerId && p.ToPeerType == PeerType.User && p.BatchId != Guid.Empty)),
            project, cancellationToken: cancellationToken);
    }
}
