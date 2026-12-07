namespace MyTelegram.QueryHandlers.InMemory.Contact;

public class GetImportedContactsByPhoneQueryHandler(
    IQueryOnlyReadModelStore<MyTelegram.ReadModel.InMemory.ImportedContactReadModel> store)
    : IQueryHandler<GetImportedContactsByPhoneQuery, IReadOnlyCollection<IImportedContactReadModel>>
{
    public async Task<IReadOnlyCollection<IImportedContactReadModel>> ExecuteQueryAsync(
        GetImportedContactsByPhoneQuery query,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(query.Phone))
        {
            return Array.Empty<IImportedContactReadModel>();
        }

        return await store.FindAsync(p => p.Phone == query.Phone, cancellationToken: cancellationToken);
    }
}
