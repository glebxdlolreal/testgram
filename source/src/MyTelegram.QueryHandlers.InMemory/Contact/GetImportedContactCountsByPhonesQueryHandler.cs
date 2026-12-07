namespace MyTelegram.QueryHandlers.InMemory.Contact;

public class GetImportedContactCountsByPhonesQueryHandler(
    IQueryOnlyReadModelStore<MyTelegram.ReadModel.InMemory.ImportedContactReadModel> store)
    : IQueryHandler<GetImportedContactCountsByPhonesQuery, IReadOnlyDictionary<string, int>>
{
    public async Task<IReadOnlyDictionary<string, int>> ExecuteQueryAsync(
        GetImportedContactCountsByPhonesQuery query,
        CancellationToken cancellationToken)
    {
        if (query.Phones.Count == 0)
        {
            return new Dictionary<string, int>();
        }

        var rows = await store.FindAsync(
            p => query.Phones.Contains(p.Phone),
            createResult: p => new PhoneImporterRow(p.Phone, p.SelfUserId),
            cancellationToken: cancellationToken);

        return rows
            .GroupBy(r => r.Phone)
            .ToDictionary(g => g.Key, g => g.Select(x => x.SelfUserId).Distinct().Count());
    }

    private sealed record PhoneImporterRow(string Phone, long SelfUserId);
}
