using MyTelegram.Schema;
using MyTelegram.Schema.Extensions;

namespace MyTelegram.QueryHandlers.InMemory.Messaging;

// ReSharper disable once UnusedMember.Global
public class GetMessagesQueryHandler(IQueryOnlyReadModelStore<MessageReadModel> store)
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
            .WhereIf(true, p => !p.IsQuickReplyMessage)
            .WhereIf(query.HasContentFilter, p => MatchesContent(p, query))
            .WhereIf(query.MessageActionType.HasValue, p => p.MessageActionType == query.MessageActionType)
            .WhereIf(q.Length >= MinTextSearchLength, p => p.Message.Contains(q))
            .WhereIf(
                query.MessageType != MessageType.Unknown && query.MessageType != MessageType.Pinned,
                p => p.MessageType == query.MessageType)
            .WhereIf(query.MessageType == MessageType.Pinned, p => p.Pinned)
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
            .WhereIf(query.MessageIdList?.Count > 0, p => query.MessageIdList!.Contains(p.MessageId))
            .WhereIf(query.ChannelHistoryMinId > 0, p => p.MessageId > query.ChannelHistoryMinId)
            .WhereIf(query.Pts > 0, p => p.Pts > query.Pts)
            .WhereIf(savedMessages, p => p.ToPeerId == query.SelfUserId &&
                (p.ToPeerType == PeerType.Self || p.ToPeerType == PeerType.User))
            .WhereIf(!savedMessages && query.Peer != null && query.Peer.PeerType != PeerType.Empty,
                p => p.ToPeerType == query.Peer!.PeerType && p.ToPeerId == query.Peer.PeerId)
            .WhereIf(query.GeneralBotTopic, p => p.TopMsgId == null || p.TopMsgId == 1 ||
                (p.ToPeerType == PeerType.Channel && !p.ForumTopic && p.ReplyToMsgId > 0))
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

    private static bool MatchesContent(MessageReadModel row, GetMessagesQuery query)
    {
        if (query.MyMentionsOnly && row.MentionedUserIds?.Contains(query.SelfUserId) != true &&
            row.Entities2?.Any(e => e is TMessageEntityMentionName m && m.UserId == query.SelfUserId ||
                e is TMessageEntityMention mention && mention.Offset >= 0 && mention.Length > 0 &&
                row.Message != null && mention.Offset <= row.Message.Length - mention.Length &&
                query.MentionNames?.Contains(row.Message.Substring(mention.Offset, mention.Length).TrimStart('@'),
                    StringComparer.OrdinalIgnoreCase) == true) != true)
            return false;

        if (query.PhoneCallMissedOnly && row.MessageAction is not TMessageActionPhoneCall { Reason: TPhoneCallDiscardReasonMissed })
            return false;

        if (!query.RoundVideoOnly && !query.RoundVoiceOnly || query.RoundVoiceOnly && row.MessageType == MessageType.Voice)
            return true;

        var media = row.Media2 ?? row.Media.ToTObject<IMessageMedia>();
        return media is TMessageMediaDocument doc && (doc.Round || doc.Document is TDocument file &&
            file.Attributes?.OfType<TDocumentAttributeVideo>().Any(a => a.RoundMessage) == true);
    }

    public async Task<IReadOnlyCollection<IMessageReadModel>> ExecuteQueryAsync(GetMessagesQuery query,
        CancellationToken cancellationToken)
    {
        var predicate = BuildBasePredicate(query);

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
}
