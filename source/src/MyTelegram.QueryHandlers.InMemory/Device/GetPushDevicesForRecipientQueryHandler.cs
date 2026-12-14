using MyTelegram.ReadModel;

namespace MyTelegram.QueryHandlers.InMemory.Device;

// OtherUids is client-supplied metadata and grants no delivery rights.
public class GetPushDevicesForRecipientQueryHandler(IQueryOnlyReadModelStore<PushDeviceReadModel> store)
    : IQueryHandler<GetPushDevicesForRecipientQuery, IReadOnlyCollection<IPushDeviceReadModel>>
{
    public async Task<IReadOnlyCollection<IPushDeviceReadModel>> ExecuteQueryAsync(
        GetPushDevicesForRecipientQuery query,
        CancellationToken cancellationToken)
    {
        var recipientUserId = query.RecipientUserId;
        return await store.FindAsync(
            p => p.UserId == recipientUserId,
            cancellationToken: cancellationToken);
    }
}
