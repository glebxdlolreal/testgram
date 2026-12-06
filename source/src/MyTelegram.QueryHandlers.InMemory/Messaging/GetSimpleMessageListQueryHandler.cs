namespace MyTelegram.QueryHandlers.InMemory.Messaging;

public class
    GetSimpleMessageListQueryHandler(IQueryOnlyReadModelStore<MessageReadModel> store) : IQueryHandler<GetSimpleMessageListQuery, IReadOnlyCollection<SimpleMessageItem>>
{
    public async Task<IReadOnlyCollection<SimpleMessageItem>> ExecuteQueryAsync(GetSimpleMessageListQuery query, CancellationToken cancellationToken)
    {
        var topMsgId = query.TopMsgId.GetValueOrDefault();
        var savedPeerId = query.SavedPeerId?.PeerId ?? 0;

        if (query.ToPeer.PeerType == PeerType.Channel)
        {
            Expression<Func<MessageReadModel, bool>> getChannelMessagesPredicate = p => p.OwnerPeerId == query.ToPeer.PeerId;
            getChannelMessagesPredicate = getChannelMessagesPredicate
                    .WhereIf(query.Pinned.HasValue, p => p.Pinned == query.Pinned!.Value)
                    .WhereIf(query.MessageIds?.Count > 0, p => query.MessageIds!.Contains(p.MessageId))
                    .WhereIf(topMsgId > 0, p => p.TopMsgId == topMsgId)
                    .WhereIf(savedPeerId > 0, p => p.SavedPeerId != null && p.SavedPeerId.PeerId == savedPeerId)
                ;

            return await store.FindAsync(getChannelMessagesPredicate,
                p => new SimpleMessageItem(p.OwnerPeerId, p.MessageId, p.ToPeerType, p.ToPeerId), limit: query.Limit,
                cancellationToken: cancellationToken);
        }

        var isSavedMessages = query.ToPeer.PeerType is PeerType.Self or PeerType.User &&
                              query.ToPeer.PeerId == query.OwnerPeerId;

        Expression<Func<MessageReadModel, bool>> predicate = p => p.OwnerPeerId == query.OwnerPeerId && !p.IsQuickReplyMessage && p.ToPeerId == query.ToPeer.PeerId;
        predicate = predicate
                .WhereIf(query.Pinned.HasValue, p => p.Pinned == query.Pinned!.Value)
                .WhereIf(query.MessageIds?.Count > 0, p => query.MessageIds!.Contains(p.MessageId))
                .WhereIf(topMsgId > 0, p => p.TopMsgId == topMsgId)
            ;

        if (savedPeerId > 0)
        {
            if (isSavedMessages && savedPeerId == query.OwnerPeerId)
            {
                predicate = predicate.And(p =>
                    (p.SavedPeerId != null && p.SavedPeerId.PeerId == savedPeerId) ||
                    (p.SavedPeerId == null &&
                     (p.FwdHeader == null ||
                      (p.FwdHeader.SavedFromPeer == null &&
                       p.FwdHeader.SavedFromName == null &&
                       (p.FwdHeader.FromId != null || p.FwdHeader.FromName == null)))));
            }
            else if (isSavedMessages)
            {
                predicate = predicate.And(p =>
                    (p.SavedPeerId != null && p.SavedPeerId.PeerId == savedPeerId) ||
                    (p.SavedPeerId == null && p.FwdHeader != null && p.FwdHeader.SavedFromPeer != null &&
                     p.FwdHeader.SavedFromPeer.PeerId == savedPeerId));
            }
            else
            {
                predicate = predicate.And(p => p.SavedPeerId != null && p.SavedPeerId.PeerId == savedPeerId);
            }
        }

        if (!query.IncludeOtherParticipantMessages)
        {
            return await store.FindAsync(predicate,
                p => new SimpleMessageItem(p.OwnerPeerId, p.MessageId, p.ToPeerType, p.ToPeerId),
                limit: query.Limit, cancellationToken: cancellationToken
            );
        }

        var batchIds = await store.FindAsync(
            predicate,
            p => p.BatchId,
            limit: query.Limit, cancellationToken: cancellationToken);

        if (batchIds.Count == 0)
        {
            return [];
        }

        //predicate = predicate.And(p => batchIds.Contains(p.BatchId));

        return await store.FindAsync(p => batchIds.Contains(p.BatchId),
            p => new SimpleMessageItem(p.OwnerPeerId, p.MessageId, p.ToPeerType, p.ToPeerId),
            cancellationToken: cancellationToken);
    }
}