using System.Text.RegularExpressions;
using MyTelegram.Domain.Aggregates.Messaging;

namespace MyTelegram.QueryHandlers.MongoDB.Messaging;

public class SearchPostsQueryHandler(IQueryOnlyReadModelStore<MessageReadModel> store,
    IQueryOnlyReadModelStore<MessageTokenReadModel> messageTokenStore)
    : IQueryHandler<SearchPostsQuery, IReadOnlyCollection<IMessageReadModel>>
{
    private const int MinTextSearchLength = 2;

    public async Task<IReadOnlyCollection<IMessageReadModel>> ExecuteQueryAsync(SearchPostsQuery query, CancellationToken cancellationToken)
    {
        if (query.Tokens?.Count > 0)
        {
            return await SearchByTokensAsync(query, cancellationToken);
        }

        var predicate = BuildPredicate(query);
        predicate = ApplyCursor(predicate, query);

        var sortOptions = new SortOptions<MessageReadModel>(p => p.Date, SortType.Descending)
            .ThenBy(p => p.OwnerPeerId, SortType.Descending)
            .ThenBy(p => p.MessageId, SortType.Descending);

        var limit = Math.Clamp(query.Limit, 1, 100);
        return await store.FindAsync(predicate,
            0,
            limit,
            sort: sortOptions,
            cancellationToken: cancellationToken);
    }

    internal static Expression<Func<MessageReadModel, bool>> BuildPredicate(SearchPostsQuery query)
    {
        var normalizedHashtag = string.IsNullOrWhiteSpace(query.Hashtag)
            ? null
            : query.Hashtag.Trim().TrimStart('#').ToLowerInvariant();
        var q = query.Query?.Trim() ?? string.Empty;

        Expression<Func<MessageReadModel, bool>> predicate = p => p.PublicPosts;
        predicate = predicate
            .WhereIf(!string.IsNullOrEmpty(normalizedHashtag), p => p.Hashtags.Contains(normalizedHashtag!))
            .WhereIf(q.Length >= MinTextSearchLength,
                p => Regex.IsMatch(p.Message, Regex.Escape(q), RegexOptions.IgnoreCase));

        return predicate;
    }

    internal static Expression<Func<MessageTokenReadModel, bool>> BuildTokenPredicate(SearchPostsQuery query)
    {
        var normalizedHashtag = string.IsNullOrWhiteSpace(query.Hashtag)
            ? null
            : query.Hashtag.Trim().TrimStart('#').ToLowerInvariant();

        Expression<Func<MessageTokenReadModel, bool>> predicate = p => p.PublicPosts;
        predicate = predicate.WhereIf(!string.IsNullOrEmpty(normalizedHashtag), p => p.Hashtags.Contains(normalizedHashtag!));

        if (query.Tokens?.Count > 0)
        {
            foreach (var token in query.Tokens)
            {
                var currentToken = token;
                predicate = predicate.And(p => p.Tokens.Contains(currentToken));
            }
        }

        return predicate;
    }

    internal static Expression<Func<MessageReadModel, bool>> ApplyCursor(
        Expression<Func<MessageReadModel, bool>> predicate,
        SearchPostsQuery query)
    {
        return ApplyCursor(predicate, query.OffsetRate, query.OffsetPeerId, query.OffsetId);
    }

    internal static Expression<Func<MessageReadModel, bool>> ApplyCursor(
        Expression<Func<MessageReadModel, bool>> predicate,
        int offsetRate,
        long offsetPeerId,
        int offsetId)
    {
        if (offsetRate <= 0)
        {
            return predicate;
        }

        var effectiveOffsetId = offsetId > 0 ? offsetId : int.MaxValue;
        return offsetPeerId != 0
            ? predicate.And(p => p.Date < offsetRate ||
                                 (p.Date == offsetRate &&
                                  (p.OwnerPeerId < offsetPeerId ||
                                   (p.OwnerPeerId == offsetPeerId && p.MessageId < effectiveOffsetId))))
            : predicate.And(p => p.Date < offsetRate || (p.Date == offsetRate && p.MessageId < effectiveOffsetId));
    }

    internal static Expression<Func<MessageTokenReadModel, bool>> ApplyTokenCursor(
        Expression<Func<MessageTokenReadModel, bool>> predicate,
        int offsetRate,
        long offsetPeerId,
        int offsetId)
    {
        if (offsetRate <= 0)
        {
            return predicate;
        }

        var effectiveOffsetId = offsetId > 0 ? offsetId : int.MaxValue;
        return offsetPeerId != 0
            ? predicate.And(p => p.Date < offsetRate ||
                                 (p.Date == offsetRate &&
                                  (p.OwnerPeerId < offsetPeerId ||
                                   (p.OwnerPeerId == offsetPeerId && p.MessageId < effectiveOffsetId))))
            : predicate.And(p => p.Date < offsetRate || (p.Date == offsetRate && p.MessageId < effectiveOffsetId));
    }

    private async Task<IReadOnlyCollection<IMessageReadModel>> SearchByTokensAsync(SearchPostsQuery query, CancellationToken cancellationToken)
    {
        var predicate = BuildTokenPredicate(query);
        predicate = ApplyTokenCursor(predicate, query.OffsetRate, query.OffsetPeerId, query.OffsetId);

        var sortOptions = new SortOptions<MessageTokenReadModel>(p => p.Date, SortType.Descending)
            .ThenBy(p => p.OwnerPeerId, SortType.Descending)
            .ThenBy(p => p.MessageId, SortType.Descending);

        var limit = Math.Clamp(query.Limit, 1, 100);
        var tokenResult = await messageTokenStore.FindAsync(predicate,
            p => new TempMessageToken(p.OwnerPeerId, p.MessageId),
            0,
            limit,
            sort: sortOptions,
            cancellationToken: cancellationToken);

        if (tokenResult.Count == 0)
        {
            return [];
        }

        var messageIds = tokenResult.Select(p => MessageId.Create(p.OwnerPeerId, p.MessageId).Value).ToList();
        var messages = await store.FindAsync(p => messageIds.Contains(p.Id), cancellationToken: cancellationToken);

        return messages
            .OrderByDescending(p => p.Date)
            .ThenByDescending(p => p.OwnerPeerId)
            .ThenByDescending(p => p.MessageId)
            .ToList();
    }
}
