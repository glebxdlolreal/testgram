namespace MyTelegram.QueryHandlers.InMemory.Contact;

public class GetImportedContactsByPhonesQueryHandler(
    IQueryOnlyReadModelStore<MyTelegram.ReadModel.InMemory.ImportedContactReadModel> store)
    : IQueryHandler<GetImportedContactsByPhonesQuery, IReadOnlyCollection<IImportedContactReadModel>>
{
    public async Task<IReadOnlyCollection<IImportedContactReadModel>> ExecuteQueryAsync(
        GetImportedContactsByPhonesQuery query,
        CancellationToken cancellationToken)
    {
        if (query.Phones.Count == 0)
        {
            return Array.Empty<IImportedContactReadModel>();
        }

        return await store.FindAsync(
            p => p.SelfUserId == query.SelfUserId && query.Phones.Contains(p.Phone),
            cancellationToken: cancellationToken);
    }
}
