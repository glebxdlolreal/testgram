using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>Returns the caller's <see href="https://corefork.telegram.org/method/payments.getSavedInfo">saved payment information</see>.</summary>
internal sealed class GetSavedInfoHandler(IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestGetSavedInfo, MyTelegram.Schema.Payments.ISavedInfo>
{
    protected override async Task<MyTelegram.Schema.Payments.ISavedInfo> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Payments.RequestGetSavedInfo obj)
    {
        var credentialsCol = mongoDatabase.GetCollection<SavedPaymentCredentialDocument>("saved-payment-credentials");
        var hasCards = await credentialsCol
            .Find(x => x.UserId == input.UserId && x.CustomerId != null && x.CustomerId != "").AnyAsync();

        var infoCol = mongoDatabase.GetCollection<SavedPaymentRequestedInfoDocument>("saved-payment-requested-info");
        var savedInfo = await infoCol.Find(x => x.UserId == input.UserId).FirstOrDefaultAsync();

        IPaymentRequestedInfo? requestedInfo = null;
        if (savedInfo?.Info is { Length: > 0 })
        {
            var buffer = new ReadOnlyMemory<byte>(savedInfo.Info);
            requestedInfo = buffer.Read<IPaymentRequestedInfo>();
        }

        return new MyTelegram.Schema.Payments.TSavedInfo
        {
            HasSavedCredentials = hasCards,
            SavedInfo = requestedInfo,
        };
    }
}
