using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.ReadModel.MongoDB;

namespace MyTelegram.QueryHandlers.MongoDB.Messaging;

// ReSharper disable once UnusedMember.Global
public class GetMessagesQueryHandler(
    IQueryOnlyReadModelStore<MessageReadModel> store,
    IQueryOnlyReadModelStore<MessageTokenReadModel> messageTokenStore)
    : IQueryHandler<GetMessagesQuery, IReadOnlyCollection<IMessageReadModel>>
{
    private const int MinTextSearchLength = 2;

    internal static Expression<Func<MessageReadModel, bool>> BuildBasePredicate(GetMessagesQuery query)
    {
        var q = query.Q?.Trim() ?? string.Empty;
        Expression<Func<MessageReadModel, bool>> predicate;
        if (query.IsSearchGlobal)
        {
            predicate = x => x.OwnerPeerId == query.OwnerPeerId;
            if (query.JoinedChannelIdList?.Count > 0)
            {
                predicate = predicate.Or(p => query.JoinedChannelIdList.Contains(p.OwnerPeerId));
            }
        }
        else
        {
            predicate = x => x.OwnerPeerId == query.OwnerPeerId;
        }

        return predicate
            // Quick reply messages are stored with their owner but belong to no chat.
            .WhereIf(true, p => !p.IsQuickReplyMessage)
            .WhereIf(query.MessageActionType.HasValue, p => p.MessageActionType == query.MessageActionType)
            .WhereIf(q.Length >= MinTextSearchLength, p => p.Message.Contains(q))
            .WhereIf(
                query.MessageType != MessageType.Unknown && query.MessageType != MessageType.Pinned,
                p => p.MessageType == query.MessageType)
            .WhereIf(query.MessageTypes?.Count > 0, p => query.MessageTypes!.Contains(p.MessageType))
            .WhereIf(query.GeoLiveOnly, p => p.GeoLivePeriod != null)
            .WhereIf(query.MinDate > 0, p => p.Date >= query.MinDate)
            .WhereIf(query.MaxDate > 0, p => p.Date <= query.MaxDate)
            .WhereIf(query.MinId > 0, p => p.MessageId > query.MinId)
            .WhereIf(query.MaxId > 0, p => p.MessageId < query.MaxId)
            .WhereIf(query.RangeMinId > 0, p => p.MessageId >= query.RangeMinId)
            .WhereIf(query.RangeMaxId > 0 && query.RangeMaxId < int.MaxValue, p => p.MessageId <= query.RangeMaxId)
            .WhereIf(query.OffsetRate > 0, p => p.Date < query.OffsetRate)
            .WhereIf(query.MessageType == MessageType.Pinned, p => p.Pinned)
            .WhereIf(query.MessageIdList?.Count > 0, p => query.MessageIdList!.Contains(p.MessageId))
            .WhereIf(query.ChannelHistoryMinId > 0, p => p.MessageId > query.ChannelHistoryMinId)
            .WhereIf(query.Pts > 0, p => p.Pts > query.Pts)
            .WhereIf(query.Peer != null && query.Peer.PeerType != PeerType.Empty,
                p => p.ToPeerType == query.Peer!.PeerType && p.ToPeerId == query.Peer.PeerId)
            // A thread holds every message whose reply chain leads back to the root, not only the
            // direct replies to it: a reply to a comment carries the root in TopMsgId instead.
            // See https://corefork.telegram.org/api/threads
            .WhereIf(query.ReplyToMsgId > 0, p => p.ReplyToMsgId == query.ReplyToMsgId || p.TopMsgId == query.ReplyToMsgId)
            .WhereIf(query.BroadcastsOnly, p => p.ToPeerType == PeerType.Channel && p.Post)
            .WhereIf(query.GroupsOnly, p => p.ToPeerType == PeerType.Channel && !p.Post)
            .WhereIf(query.UsersOnly, p => p.ToPeerType == PeerType.User)
            .WhereIf(query.FilterSenderUserId > 0, p => p.SenderUserId == query.FilterSenderUserId)
            .WhereIf(query.FilterSenderChannelId > 0,
                p => p.SenderPeerId == query.FilterSenderChannelId ||
                     (p.SendAs != null && p.SendAs.PeerType == PeerType.Channel && p.SendAs.PeerId == query.FilterSenderChannelId))
            .WhereIf(query.SavedPeerId != null,
                p => p.SavedPeerId != null &&
                     p.SavedPeerId.PeerId == query.SavedPeerId!.PeerId &&
                     (p.SavedPeerId.PeerType == query.SavedPeerId.PeerType ||
                      ((query.SavedPeerId.PeerType == PeerType.Self || query.SavedPeerId.PeerType == PeerType.User) &&
                       (p.SavedPeerId.PeerType == PeerType.Self || p.SavedPeerId.PeerType == PeerType.User))));
    }

    public async Task<IReadOnlyCollection<IMessageReadModel>> ExecuteQueryAsync(GetMessagesQuery query,
        CancellationToken cancellationToken)
    {
        if (query.Tokens?.Count > 0)
        {
            return await SearchByKeywordAsync(query, cancellationToken);
        }

        var predicate = BuildBasePredicate(query);

        if (query.Offset?.LoadType == LoadType.AroundMessage)
        {
            var aroundMessageId = query.Offset.OffsetId;
            if (aroundMessageId <= 0 && query.OffsetDate > 0)
            {
                var newerCount = Math.Max(0, -query.Offset.AddOffset);
                var olderCount = Math.Max(1, query.Limit - newerCount);
                var olderPred = predicate.And(p => p.Date <= query.OffsetDate);
                var newerPred = predicate.And(p => p.Date > query.OffsetDate);
                var older = await store.FindAsync(olderPred, 0, olderCount,
                    new SortOptions<MessageReadModel>(p => p.MessageId, SortType.Descending), cancellationToken);
                var newer = newerCount > 0
                    ? await store.FindAsync(newerPred, 0, newerCount,
                        new SortOptions<MessageReadModel>(p => p.MessageId, SortType.Ascending), cancellationToken)
                    : [];
                return older.Concat(newer).OrderByDescending(p => p.MessageId).ToList();
            }

            var predicate1 = predicate.And(p => p.MessageId <= aroundMessageId);
            var sortOptions1 = new SortOptions<MessageReadModel>(p => p.MessageId, SortType.Descending);
            var predicate2 = predicate.And(p => p.MessageId > aroundMessageId);
            var sortOptions2 = new SortOptions<MessageReadModel>(p => p.MessageId, SortType.Ascending);
            var limit2 = query.Offset.AddOffset < -1 && -query.Offset.AddOffset < query.Limit
                ? (-query.Offset.AddOffset) - 1
                : query.Limit / 2;
            var limit1 = Math.Max(1, query.Limit - limit2);

            var part1Result = await store.FindAsync(predicate1,
                0,
                limit1,
                sort: sortOptions1,
                cancellationToken: cancellationToken);

            var part2Result = limit2 > 0
                ? await store.FindAsync(predicate2,
                    0,
                    limit2,
                    sort: sortOptions2,
                    cancellationToken: cancellationToken)
                : [];

            return part1Result.Concat(part2Result).OrderByDescending(p => p.MessageId).ToList();
        }

        if (query.Offset?.LoadType == LoadType.Forward)
        {
            if (query.OffsetDate > 0 && query.Offset.FromId <= 0)
            {
                predicate = predicate.And(p => p.Date > query.OffsetDate);
            }
            else if (query.Offset.FromId > 0)
            {
                var fromId = query.Offset.FromId;
                predicate = query.Offset.Inclusive
                    ? predicate.And(p => p.MessageId >= fromId)
                    : predicate.And(p => p.MessageId > fromId);
            }
        }
        else
        {
            if (query.Offset is { LoadType: LoadType.Backward, MaxId: > 0 })
            {
                var maxId = query.Offset.MaxId;
                predicate = query.Offset.Inclusive
                    ? predicate.And(p => p.MessageId <= maxId)
                    : predicate.And(p => p.MessageId < maxId);
            }

            if (query.OffsetDate > 0)
            {
                predicate = predicate.And(p => p.Date <= query.OffsetDate);
            }
        }

        var sortOptions = query.Offset?.LoadType == LoadType.Forward
            ? new SortOptions<MessageReadModel>(p => p.MessageId, SortType.Ascending)
            : new SortOptions<MessageReadModel>(p => p.MessageId, SortType.Descending);
        var skip = Math.Max(0, query.Offset?.Skip ?? 0);

        var result = await store.FindAsync(predicate,
            skip,
            query.Limit,
            sort: sortOptions,
            cancellationToken: cancellationToken);

        return result.OrderByDescending(p => p.MessageId).ToList();
    }

    internal static Expression<Func<MessageTokenReadModel, bool>> BuildTokenBasePredicate(GetMessagesQuery query)
    {
        Expression<Func<MessageTokenReadModel, bool>> predicate;
        if (query.IsSearchGlobal)
        {
            predicate = x => x.OwnerPeerId == query.OwnerPeerId;
            if (query.JoinedChannelIdList?.Count > 0)
            {
                predicate = predicate.Or(p => query.JoinedChannelIdList.Contains(p.OwnerPeerId));
            }
        }
        else
        {
            predicate = x => x.OwnerPeerId == query.OwnerPeerId;
        }

        return predicate
            .WhereIf(query.Tokens?.Count > 0, p => query.Tokens!.Any(x => p.Tokens.Contains(x)))
            .WhereIf(
                query.MessageType != MessageType.Unknown && query.MessageType != MessageType.Pinned,
                p => p.MessageType == query.MessageType)
            .WhereIf(query.MessageType == MessageType.Pinned, p => p.Pinned)
            .WhereIf(query.MessageTypes?.Count > 0, p => query.MessageTypes!.Contains(p.MessageType))
            .WhereIf(query.MinDate > 0, p => p.Date >= query.MinDate)
            .WhereIf(query.MaxDate > 0, p => p.Date <= query.MaxDate)
            .WhereIf(query.MinId > 0, p => p.MessageId > query.MinId)
            .WhereIf(query.MaxId > 0, p => p.MessageId < query.MaxId)
            .WhereIf(query.RangeMinId > 0, p => p.MessageId >= query.RangeMinId)
            .WhereIf(query.RangeMaxId > 0 && query.RangeMaxId < int.MaxValue, p => p.MessageId <= query.RangeMaxId)
            .WhereIf(query.OffsetRate > 0, p => p.Date < query.OffsetRate)
            .WhereIf(query.MessageIdList?.Count > 0, p => query.MessageIdList!.Contains(p.MessageId))
            .WhereIf(query.ChannelHistoryMinId > 0, p => p.MessageId > query.ChannelHistoryMinId)
            .WhereIf(query.Peer != null && query.Peer.PeerType != PeerType.Empty,
                p => p.ToPeerType == query.Peer!.PeerType && p.ToPeerId == query.Peer.PeerId)
            .WhereIf(query.ReplyToMsgId > 0, p => p.ReplyToMsgId == query.ReplyToMsgId || p.TopMsgId == query.ReplyToMsgId)
            .WhereIf(query.BroadcastsOnly, p => p.ToPeerType == PeerType.Channel && p.Post)
            .WhereIf(query.GroupsOnly, p => p.ToPeerType == PeerType.Channel && !p.Post)
            .WhereIf(query.UsersOnly, p => p.ToPeerType == PeerType.User)
            .WhereIf(query.FilterSenderUserId > 0, p => p.SenderUserId == query.FilterSenderUserId)
            .WhereIf(query.SavedPeerId != null,
                p => p.SavedPeerId != null &&
                     p.SavedPeerId.PeerId == query.SavedPeerId!.PeerId &&
                     (p.SavedPeerId.PeerType == query.SavedPeerId.PeerType ||
                      ((query.SavedPeerId.PeerType == PeerType.Self || query.SavedPeerId.PeerType == PeerType.User) &&
                       (p.SavedPeerId.PeerType == PeerType.Self || p.SavedPeerId.PeerType == PeerType.User))));
    }

    private async Task<IReadOnlyCollection<IMessageReadModel>> SearchByKeywordAsync(GetMessagesQuery query, CancellationToken cancellationToken)
    {
        var predicate = BuildTokenBasePredicate(query);

        if (query.Offset?.LoadType == LoadType.AroundMessage)
        {
            var aroundMessageId = query.Offset.OffsetId;
            var predicate1 = predicate.And(p => p.MessageId <= aroundMessageId);
            var sortOptions1 = new SortOptions<MessageTokenReadModel>(p => p.MessageId, SortType.Descending);
            var predicate2 = predicate.And(p => p.MessageId > aroundMessageId);
            var sortOptions2 = new SortOptions<MessageTokenReadModel>(p => p.MessageId, SortType.Ascending);
            var limit = query.Limit / 2;

            var part1Result = await messageTokenStore.FindAsync(predicate1,
                p => new TempMessageToken(p.OwnerPeerId, p.MessageId),
                0,
                limit,
                sort: sortOptions1,
                cancellationToken: cancellationToken);

            var part2Result = await messageTokenStore.FindAsync(predicate2,
                p => new TempMessageToken(p.OwnerPeerId, p.MessageId),
                0,
                limit,
                sort: sortOptions2,
                cancellationToken: cancellationToken);

            var allResults = part1Result.Concat(part2Result).OrderByDescending(p => p.MessageId).ToList();
            var messageIds = allResults.Select(p => MessageId.Create(p.OwnerPeerId, p.MessageId).Value).ToList();
            var loaded = await store.FindAsync(p => messageIds.Contains(p.Id), cancellationToken: cancellationToken);
            return FilterBySenderChannelIfNeeded(loaded, query.FilterSenderChannelId)
                .OrderByDescending(p => p.MessageId)
                .ToList();
        }

        if (query.Offset?.LoadType == LoadType.Forward)
        {
            if (query.OffsetDate > 0 && query.Offset.FromId <= 0)
            {
                predicate = predicate.And(p => p.Date > query.OffsetDate);
            }
            else if (query.Offset.FromId > 0)
            {
                var fromId = query.Offset.FromId;
                predicate = query.Offset.Inclusive
                    ? predicate.And(p => p.MessageId >= fromId)
                    : predicate.And(p => p.MessageId > fromId);
            }
        }
        else
        {
            if (query.Offset is { LoadType: LoadType.Backward, MaxId: > 0 })
            {
                var maxId = query.Offset.MaxId;
                predicate = query.Offset.Inclusive
                    ? predicate.And(p => p.MessageId <= maxId)
                    : predicate.And(p => p.MessageId < maxId);
            }

            if (query.OffsetDate > 0)
            {
                predicate = predicate.And(p => p.Date <= query.OffsetDate);
            }
        }

        var sortOptions = query.Offset?.LoadType == LoadType.Forward
            ? new SortOptions<MessageTokenReadModel>(p => p.MessageId, SortType.Ascending)
            : new SortOptions<MessageTokenReadModel>(p => p.MessageId, SortType.Descending);
        var skip = Math.Max(0, query.Offset?.Skip ?? 0);

        var result = await messageTokenStore.FindAsync(predicate,
            p => new TempMessageToken(p.OwnerPeerId, p.MessageId),
            skip,
            query.Limit,
            sort: sortOptions,
            cancellationToken: cancellationToken);

        var messageTokenResult = result.OrderByDescending(p => p.MessageId).ToList();
        var ids = messageTokenResult.Select(p => MessageId.Create(p.OwnerPeerId, p.MessageId).Value).ToList();
        var messages = await store.FindAsync(p => ids.Contains(p.Id), cancellationToken: cancellationToken);
        return FilterBySenderChannelIfNeeded(messages, query.FilterSenderChannelId)
            .OrderByDescending(p => p.MessageId)
            .ToList();
    }

    private static IEnumerable<MessageReadModel> FilterBySenderChannelIfNeeded(
        IReadOnlyCollection<MessageReadModel> messages,
        long filterSenderChannelId)
    {
        if (filterSenderChannelId <= 0)
        {
            return messages;
        }

        return messages.Where(p =>
            p.SenderPeerId == filterSenderChannelId ||
            (p.SendAs != null && p.SendAs.PeerType == PeerType.Channel && p.SendAs.PeerId == filterSenderChannelId));
    }
}

public record TempMessageToken(long OwnerPeerId, int MessageId);
