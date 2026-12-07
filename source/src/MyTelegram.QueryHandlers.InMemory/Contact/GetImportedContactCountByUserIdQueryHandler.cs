namespace MyTelegram.QueryHandlers.InMemory.Contact;

public class GetImportedContactCountByUserIdQueryHandler(
    IQueryOnlyReadModelStore<MyTelegram.ReadModel.InMemory.ImportedContactReadModel> store)
    : IQueryHandler<GetImportedContactCountByUserIdQuery, int>
{
    public async Task<int> ExecuteQueryAsync(
        GetImportedContactCountByUserIdQuery query,
        CancellationToken cancellationToken)
    {
        return (int)await store.CountAsync(p => p.SelfUserId == query.UserId, cancellationToken);
    }
}
