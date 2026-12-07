namespace MyTelegram.QueryHandlers.MongoDB.Contact;

public class GetImportedContactsByPhoneQueryHandler(
    IQueryOnlyReadModelStore<MyTelegram.ReadModel.MongoDB.ImportedContactReadModel> store)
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
