namespace MyTelegram.QueryHandlers.MongoDB.Contact;

public class SearchContactQueryHandler(IQueryOnlyReadModelStore<ContactReadModel> store) : IQueryHandler<SearchContactQuery, IReadOnlyCollection<IContactReadModel>>
{
    private const int MinKeywordLength = 2;
    private const int MaxLimit = 50;

    public async Task<IReadOnlyCollection<IContactReadModel>> ExecuteQueryAsync(SearchContactQuery query,
        CancellationToken cancellationToken)
    {
        var q = query.Keyword?.Trim();
        if (string.IsNullOrEmpty(q) || q.Length < MinKeywordLength)
        {
            return Array.Empty<IContactReadModel>();
        }

        var limit = query.Limit <= 0 ? 20 : Math.Min(query.Limit, MaxLimit);
        var qLower = q.ToLowerInvariant();
        var qDigits = new string(q.Where(char.IsAsciiDigit).ToArray());

        // A user's contact list is indexed by SelfUserId; loading it and matching with
        // OrdinalIgnoreCase avoids case-sensitivity misses (e.g. searching "alice" for "Alice"
        // or Cyrillic/Unicode mixed case) and matches full "First Last" names cleanly.
        var results = await store.FindAsync(p => p.SelfUserId == query.SelfUserId,
            cancellationToken: cancellationToken);

        return results
            .Where(c =>
                c.FirstName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(c.LastName) && c.LastName.Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(c.LastName) && $"{c.FirstName} {c.LastName}".Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(c.Phone) && (c.Phone.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                                    (qDigits.Length >= MinKeywordLength && c.Phone.Contains(qDigits, StringComparison.Ordinal)))))
            .OrderByDescending(c => c.FirstName.StartsWith(qLower, StringComparison.OrdinalIgnoreCase) ? 2 :
                                    (!string.IsNullOrEmpty(c.LastName) && c.LastName.StartsWith(qLower, StringComparison.OrdinalIgnoreCase)) ? 1 : 0)
            .ThenBy(c => c.FirstName, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();
    }
}
