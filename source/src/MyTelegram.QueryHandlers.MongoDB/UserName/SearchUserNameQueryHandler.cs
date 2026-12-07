namespace MyTelegram.QueryHandlers.MongoDB.UserName;

public class SearchUserNameQueryHandler(IQueryOnlyReadModelStore<UserNameReadModel> store) : IQueryHandler<SearchUserNameQuery, IReadOnlyCollection<IUserNameReadModel>>
{
    private const int MinKeywordLength = 2;
    private const int MaxLimit = 50;

    public async Task<IReadOnlyCollection<IUserNameReadModel>> ExecuteQueryAsync(SearchUserNameQuery query,
        CancellationToken cancellationToken)
    {
        var q = query.Keyword?.Trim();
        if (string.IsNullOrEmpty(q))
        {
            return Array.Empty<IUserNameReadModel>();
        }

        if (q.StartsWith('@'))
        {
            q = q[1..].Trim();
        }

        if (q.Length < MinKeywordLength)
        {
            return Array.Empty<IUserNameReadModel>();
        }

        var qLower = q.ToLowerInvariant();

        var results = await store.FindAsync(
            p => p.UserName.ToLower().Contains(qLower),
            limit: MaxLimit * 3,
            cancellationToken: cancellationToken);

        return results
            .Where(u => u.UserName.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(u => u.UserName.Equals(qLower, StringComparison.OrdinalIgnoreCase) ? 3 : 0)
            .ThenByDescending(u => u.UserName.StartsWith(qLower, StringComparison.OrdinalIgnoreCase) ? 2 : 0)
            .ThenByDescending(u => u.UserName.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(u => u.UserName.Length)
            .ThenBy(u => u.UserName)
            .Take(MaxLimit)
            .ToList();
    }
}
