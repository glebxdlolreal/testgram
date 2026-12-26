using MyTelegram.Domain.Aggregates.Messaging;
using MyTelegram.ReadModel.MongoDB;

namespace MyTelegram.QueryHandlers.MongoDB.Messaging;

// ReSharper disable once UnusedMember.Global
public class GetMessagesQueryHandler(
    IQueryOnlyReadModelStore<MessageReadModel> store,
    IQueryOnlyReadModelStore<MessageTokenReadModel> messageTokenStore,
    IMongoDatabase database,
    MyTelegram.Domain.Shared.IMessageEncryptionHelper encryption)
    : IQueryHandler<GetMessagesQuery, IReadOnlyCollection<IMessageReadModel>>
{
    private const int MinTextSearchLength = 2;

    internal static Expression<Func<MessageReadModel, bool>> BuildBasePredicate(GetMessagesQuery query)
    {
        var q = query.Q?.Trim() ?? string.Empty;
        Expression<Func<MessageReadModel, bool>> predicate;
        if (query.IsSearchGlobal)
        {
            predicate = x => !query.CommunityOnly && x.OwnerPeerId == query.OwnerPeerId;
            if (query.JoinedChannelIdList?.Count > 0)
            {
                predicate = predicate.Or(p => query.JoinedChannelIdList.Contains(p.OwnerPeerId));
            }
        }
        else
        {
            predicate = x => x.OwnerPeerId == query.OwnerPeerId;
        }

        var offsetRate = query.OffsetRate;
        var offsetRateId = query.OffsetRateId;
        var offsetOwner = query.OffsetOwnerPeerId;
        var savedMessages = SavedMessagesHelper.IsSavedMessagesPeer(query.Peer, query.SelfUserId);

        return predicate
            // Quick reply messages are stored with their owner but belong to no chat.
            .WhereIf(true, p => !p.IsQuickReplyMessage)
            .WhereIf(query.MessageActionType.HasValue, p => p.MessageActionType == query.MessageActionType)
            .WhereIf(query.SearchMode == MessageSearchMode.Text && q.Length >= MinTextSearchLength, p => p.Message.Contains(q))
            .WhereIf(
                query.MessageType != MessageType.Unknown && query.MessageType != MessageType.Pinned,
                p => p.MessageType == query.MessageType)
            .WhereIf(query.MessageTypes?.Count > 0, p => query.MessageTypes!.Contains(p.MessageType))
            .WhereIf(query.UrlOnly, p => p.HasUrl || p.MessageType == MessageType.Url)
            .WhereIf(query.GeoLiveOnly, p => p.GeoLivePeriod != null)
            .WhereIf(query.Offset == null && query.MinDate > 0, p => p.Date >= query.MinDate)
            .WhereIf(query.Offset == null && query.MaxDate > 0, p => p.Date <= query.MaxDate)
            .WhereIf(query.Offset == null && query.MinId > 0, p => p.MessageId > query.MinId)
            .WhereIf(query.Offset == null && query.MaxId > 0, p => p.MessageId < query.MaxId)
            .WhereIf(query.RangeMinId > 0, p => p.MessageId >= query.RangeMinId)
            .WhereIf(query.RangeMaxId > 0 && query.RangeMaxId < int.MaxValue, p => p.MessageId <= query.RangeMaxId)
            .WhereIf(offsetRate > 0, p => p.Date < offsetRate || p.Date == offsetRate &&
                (p.MessageId < offsetRateId || p.MessageId == offsetRateId && offsetOwner != 0 && p.OwnerPeerId < offsetOwner))
            .WhereIf(query.MessageType == MessageType.Pinned, p => p.Pinned)
            .WhereIf(query.MessageIdList?.Count > 0, p => query.MessageIdList!.Contains(p.MessageId))
            .WhereIf(query.ChannelHistoryMinId > 0, p => p.MessageId > query.ChannelHistoryMinId)
            .WhereIf(query.Pts > 0, p => p.Pts > query.Pts)
            .WhereIf(savedMessages, p => p.ToPeerId == query.SelfUserId &&
                (p.ToPeerType == PeerType.Self || p.ToPeerType == PeerType.User))
            .WhereIf(!savedMessages && query.Peer != null && query.Peer.PeerType != PeerType.Empty,
                p => p.ToPeerType == query.Peer!.PeerType && p.ToPeerId == query.Peer.PeerId)
            // A thread holds every message whose reply chain leads back to the root, not only the
            // direct replies to it: a reply to a comment carries the root in TopMsgId instead.
            // See https://corefork.telegram.org/api/threads
            .WhereIf(query.GeneralBotTopic, p => p.TopMsgId == null || p.TopMsgId == 1)
            .WhereIf(!query.GeneralBotTopic && query.ReplyToMsgId > 0, p => p.ReplyToMsgId == query.ReplyToMsgId || p.TopMsgId == query.ReplyToMsgId)
            .WhereIf(query.FolderPeerIds != null, p => query.FolderPeerIds!.Contains(p.ToPeerId))
            .WhereIf(query.BroadcastsOnly, p => p.ToPeerType == PeerType.Channel)
            .WhereIf(query.GroupsOnly, p => p.ToPeerType == PeerType.Chat || p.ToPeerType == PeerType.Channel)
            .WhereIf(query.UsersOnly, p => p.ToPeerType == PeerType.User || p.ToPeerType == PeerType.Self)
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
        if (query.SearchMode != MessageSearchMode.Text)
        {
            async Task<IReadOnlyCollection<MessageReadModel>> Slice(Expression<Func<MessageReadModel, bool>> filter,
                int skip, int limit, bool ascending)
            {
                var page = new List<MessageReadModel>();
                await MessageSearchPipeline.ReadAsync(database, encryption, query, filter, cancellationToken,
                    page, skip, limit, ascending);
                return page;
            }

            if (query.Offset != null && !query.IsSearchGlobal)
                return await OffsetPagination.FindAsync<MessageReadModel, MessageReadModel>(query.Offset, predicate,
                    p => p.MessageId, p => p.Date, Slice);
            if (query.Offset != null)
                predicate = OffsetPagination.ApplyFilters(predicate, query.Offset, p => p.MessageId, p => p.Date);
            return await Slice(predicate, 0, query.Offset?.Limit ?? query.Limit, false);
        }

        if (query.IsSearchGlobal)
        {
            if (query.Offset != null)
            {
                predicate = OffsetPagination.ApplyFilters(predicate, query.Offset, p => p.MessageId, p => p.Date);
            }

            return await store.FindAsync(predicate,
                0,
                query.Offset?.Limit ?? query.Limit,
                sort: new SortOptions<MessageReadModel>(p => p.Date, SortType.Descending)
                    .ThenBy(p => p.MessageId, SortType.Descending).ThenBy(p => p.OwnerPeerId, SortType.Descending),
                cancellationToken: cancellationToken);
        }

        if (query.Offset != null)
        {
            return await OffsetPagination.FindAsync(query.Offset,
                predicate,
                p => p.MessageId,
                p => p.Date,
                (filter, skip, limit, ascending) => store.FindAsync(filter,
                    skip,
                    limit,
                    sort: new SortOptions<MessageReadModel>(p => p.MessageId, ascending ? SortType.Ascending : SortType.Descending),
                    cancellationToken: cancellationToken));
        }

        if (query.SortByPtsAscending)
        {
            // updates.getDifference/getChannelDifference: the oldest changes after the client pts must be returned first
            return await store.FindAsync(predicate,
                0,
                query.Limit,
                sort: new SortOptions<MessageReadModel>(p => p.Pts, SortType.Ascending),
                cancellationToken: cancellationToken);
        }

        var result = await store.FindAsync(predicate,
            0,
            query.Limit,
            sort: new SortOptions<MessageReadModel>(p => p.MessageId, SortType.Descending),
            cancellationToken: cancellationToken);

        return result.OrderByDescending(p => p.MessageId).ToList();
    }

    internal static Expression<Func<MessageTokenReadModel, bool>> BuildTokenBasePredicate(GetMessagesQuery query)
    {
        Expression<Func<MessageTokenReadModel, bool>> predicate;
        if (query.IsSearchGlobal)
        {
            predicate = x => !query.CommunityOnly && x.OwnerPeerId == query.OwnerPeerId;
            if (query.JoinedChannelIdList?.Count > 0)
            {
                predicate = predicate.Or(p => query.JoinedChannelIdList.Contains(p.OwnerPeerId));
            }
        }
        else
        {
            predicate = x => x.OwnerPeerId == query.OwnerPeerId;
        }

        var offsetRate = query.OffsetRate;
        var offsetRateId = query.OffsetRateId;
        var offsetOwner = query.OffsetOwnerPeerId;
        var savedMessages = SavedMessagesHelper.IsSavedMessagesPeer(query.Peer, query.SelfUserId);

        return predicate
            .WhereIf(query.Tokens?.Count > 0, p => query.Tokens!.Any(x => p.Tokens.Contains(x)))
            .WhereIf(
                query.MessageType != MessageType.Unknown && query.MessageType != MessageType.Pinned,
                p => p.MessageType == query.MessageType)
            .WhereIf(query.MessageType == MessageType.Pinned, p => p.Pinned)
            .WhereIf(query.MessageTypes?.Count > 0, p => query.MessageTypes!.Contains(p.MessageType))
            .WhereIf(query.Offset == null && query.MinDate > 0, p => p.Date >= query.MinDate)
            .WhereIf(query.Offset == null && query.MaxDate > 0, p => p.Date <= query.MaxDate)
            .WhereIf(query.Offset == null && query.MinId > 0, p => p.MessageId > query.MinId)
            .WhereIf(query.Offset == null && query.MaxId > 0, p => p.MessageId < query.MaxId)
            .WhereIf(query.RangeMinId > 0, p => p.MessageId >= query.RangeMinId)
            .WhereIf(query.RangeMaxId > 0 && query.RangeMaxId < int.MaxValue, p => p.MessageId <= query.RangeMaxId)
            .WhereIf(offsetRate > 0, p => p.Date < offsetRate || p.Date == offsetRate &&
                (p.MessageId < offsetRateId || p.MessageId == offsetRateId && offsetOwner != 0 && p.OwnerPeerId < offsetOwner))
            .WhereIf(query.MessageIdList?.Count > 0, p => query.MessageIdList!.Contains(p.MessageId))
            .WhereIf(query.ChannelHistoryMinId > 0, p => p.MessageId > query.ChannelHistoryMinId)
            .WhereIf(savedMessages, p => p.ToPeerId == query.SelfUserId &&
                (p.ToPeerType == PeerType.Self || p.ToPeerType == PeerType.User))
            .WhereIf(!savedMessages && query.Peer != null && query.Peer.PeerType != PeerType.Empty,
                p => p.ToPeerType == query.Peer!.PeerType && p.ToPeerId == query.Peer.PeerId)
            .WhereIf(query.GeneralBotTopic, p => p.TopMsgId == null || p.TopMsgId == 1)
            .WhereIf(!query.GeneralBotTopic && query.ReplyToMsgId > 0, p => p.ReplyToMsgId == query.ReplyToMsgId || p.TopMsgId == query.ReplyToMsgId)
            .WhereIf(query.FolderPeerIds != null, p => query.FolderPeerIds!.Contains(p.ToPeerId))
            .WhereIf(query.BroadcastsOnly, p => p.ToPeerType == PeerType.Channel)
            .WhereIf(query.GroupsOnly, p => p.ToPeerType == PeerType.Chat || p.ToPeerType == PeerType.Channel)
            .WhereIf(query.UsersOnly, p => p.ToPeerType == PeerType.User || p.ToPeerType == PeerType.Self)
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
        if (query.IsSearchGlobal)
        {
            if (query.Offset != null)
            {
                predicate = OffsetPagination.ApplyFilters(predicate, query.Offset, p => p.MessageId, p => p.Date);
            }

            var limit = query.Offset?.Limit ?? query.Limit;
            var sort = new SortOptions<MessageTokenReadModel>(p => p.Date, SortType.Descending)
                .ThenBy(p => p.MessageId, SortType.Descending).ThenBy(p => p.OwnerPeerId, SortType.Descending);
            var page = new List<IMessageReadModel>();
            var skip = 0;
            while (page.Count < limit)
            {
                var batch = await messageTokenStore.FindAsync(predicate,
                    p => new TempMessageToken(p.OwnerPeerId, p.MessageId), skip, limit, sort, cancellationToken);
                if (batch.Count == 0) break;

                var rows = await LoadTokenMessagesAsync(query, batch, cancellationToken);
                page.AddRange(rows.Where(row => !row.IsQuickReplyMessage)
                    .OrderByDescending(row => row.Date).ThenByDescending(row => row.MessageId)
                    .ThenByDescending(row => row.OwnerPeerId).Take(limit - page.Count));
                if (batch.Count < limit) break;
                skip += batch.Count;
            }

            return page;
        }

        List<TempMessageToken> tokens;

        if (query.Offset != null)
        {
            tokens = await OffsetPagination.FindAsync<MessageTokenReadModel, TempMessageToken>(query.Offset,
                predicate,
                p => p.MessageId,
                p => p.Date,
                (filter, skip, limit, ascending) => messageTokenStore.FindAsync(filter,
                    p => new TempMessageToken(p.OwnerPeerId, p.MessageId),
                    skip,
                    limit,
                    sort: new SortOptions<MessageTokenReadModel>(p => p.MessageId, ascending ? SortType.Ascending : SortType.Descending),
                    cancellationToken: cancellationToken));
        }
        else
        {
            var sortOptions = new SortOptions<MessageTokenReadModel>(p => p.MessageId);
            var result = await messageTokenStore.FindAsync(predicate,
                p => new TempMessageToken(p.OwnerPeerId, p.MessageId),
                0,
                query.Limit,
                sort: sortOptions,
                cancellationToken: cancellationToken);
            tokens = result.ToList();
        }

        var matches = await LoadTokenMessagesAsync(query, tokens, cancellationToken);
        return matches.OrderByDescending(p => p.MessageId).ToList();
    }

    private async Task<IEnumerable<MessageReadModel>> LoadTokenMessagesAsync(GetMessagesQuery query,
        IReadOnlyCollection<TempMessageToken> tokens, CancellationToken cancellationToken)
    {
        if (tokens.Count == 0)
        {
            return [];
        }

        var ids = tokens.Select(p => MessageId.Create(p.OwnerPeerId, p.MessageId).Value).ToList();
        var messages = await store.FindAsync(p => ids.Contains(p.Id), cancellationToken: cancellationToken);
        var filtered = FilterBySenderChannelIfNeeded(messages, query.FilterSenderChannelId);
        if (query.MessageActionType.HasValue)
        {
            filtered = filtered.Where(p => p.MessageActionType == query.MessageActionType.Value);
        }

        if (query.UrlOnly)
        {
            filtered = filtered.Where(p => p.HasUrl || p.MessageType == MessageType.Url);
        }

        return filtered;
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
