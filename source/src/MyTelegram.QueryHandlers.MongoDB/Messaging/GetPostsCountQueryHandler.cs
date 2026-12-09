using System.Text.RegularExpressions;

namespace MyTelegram.QueryHandlers.MongoDB.Messaging;

public class GetPostsCountQueryHandler(IQueryOnlyReadModelStore<MessageReadModel> store,
    IQueryOnlyReadModelStore<MessageTokenReadModel> messageTokenStore)
    : IQueryHandler<GetPostsCountQuery, int>
{
    private const int MinTextSearchLength = 2;

    public async Task<int> ExecuteQueryAsync(GetPostsCountQuery query, CancellationToken cancellationToken)
    {
        var normalizedHashtag = string.IsNullOrWhiteSpace(query.Hashtag)
            ? null
            : query.Hashtag.Trim().TrimStart('#').ToLowerInvariant();
        var q = query.Query?.Trim() ?? string.Empty;

        if (query.Tokens?.Count > 0)
        {
            Expression<Func<MessageTokenReadModel, bool>> tokenPredicate = p => p.PublicPosts;
            tokenPredicate = tokenPredicate.WhereIf(!string.IsNullOrEmpty(normalizedHashtag),
                p => p.Hashtags.Contains(normalizedHashtag!));
            foreach (var token in query.Tokens)
            {
                var currentToken = token;
                tokenPredicate = tokenPredicate.And(p => p.Tokens.Contains(currentToken));
            }

            tokenPredicate = SearchPostsQueryHandler.ApplyTokenCursor(tokenPredicate, query.OffsetRate, query.OffsetPeerId, query.OffsetId);
            return (int)await messageTokenStore.CountAsync(tokenPredicate, cancellationToken);
        }

        Expression<Func<MessageReadModel, bool>> predicate = p => p.PublicPosts;
        predicate = predicate
            .WhereIf(!string.IsNullOrEmpty(normalizedHashtag), p => p.Hashtags.Contains(normalizedHashtag!))
            .WhereIf(q.Length >= MinTextSearchLength,
                p => Regex.IsMatch(p.Message, Regex.Escape(q), RegexOptions.IgnoreCase));
        predicate = SearchPostsQueryHandler.ApplyCursor(predicate, query.OffsetRate, query.OffsetPeerId, query.OffsetId);

        return (int)await store.CountAsync(predicate, cancellationToken);
    }
}
