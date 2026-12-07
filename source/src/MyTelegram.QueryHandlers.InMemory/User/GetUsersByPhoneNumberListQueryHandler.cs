namespace MyTelegram.QueryHandlers.InMemory.User;

public class GetUsersByPhoneNumberListQueryHandler(IQueryOnlyReadModelStore<UserReadModel> store)
    : IQueryHandler<GetUsersByPhoneNumberListQuery, IReadOnlyCollection<IUserReadModel>>
{
    public async Task<IReadOnlyCollection<IUserReadModel>> ExecuteQueryAsync(
        GetUsersByPhoneNumberListQuery query,
        CancellationToken cancellationToken)
    {
        if (query.PhoneNumbers.Count == 0)
        {
            return Array.Empty<IUserReadModel>();
        }

        return await store.FindAsync(
            p => query.PhoneNumbers.Contains(p.PhoneNumber),
            cancellationToken: cancellationToken);
    }
}
