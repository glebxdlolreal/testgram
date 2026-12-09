using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Invalidate the specified login codes, see <a href="https://corefork.telegram.org/api/auth#invalidating-login-codes">here »</a> for more info.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.invalidateSignInCodes"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class InvalidateSignInCodesHandler(
    IUserAppService userAppService,
    IMongoDatabase database,
    ICommandBus commandBus)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestInvalidateSignInCodes, IBool>
{
    private const string AppCodeCollectionName = "eventflow-appcodereadmodel";

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestInvalidateSignInCodes obj)
    {
        if (obj.Codes == null || obj.Codes.Count == 0)
        {
            return new TBoolTrue();
        }

        var user = await userAppService.GetAsync((long?)input.UserId);
        var phoneNumber = user?.PhoneNumber?.ToPhoneNumber();
        if (string.IsNullOrEmpty(phoneNumber))
        {
            return new TBoolTrue();
        }

        var normalizedCodes = obj.Codes
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (normalizedCodes.Count == 0)
        {
            return new TBoolTrue();
        }

        var now = CurrentDate;
        var collection = database.GetCollection<AppCodeReadModel>(AppCodeCollectionName);
        var filter = Builders<AppCodeReadModel>.Filter.And(
            Builders<AppCodeReadModel>.Filter.Eq(p => p.PhoneNumber, phoneNumber),
            Builders<AppCodeReadModel>.Filter.In(p => p.Code, normalizedCodes),
            Builders<AppCodeReadModel>.Filter.Gte(p => p.Expire, now),
            Builders<AppCodeReadModel>.Filter.Ne(p => p.Canceled, true));

        var activeCodes = await collection.Find(filter).ToListAsync();
        foreach (var appCode in activeCodes)
        {
            if (string.IsNullOrEmpty(appCode.PhoneCodeHash))
            {
                continue;
            }

            var detachedRequest = input.ToRequestInfo() with
            {
                ReqMsgId = DateTime.UtcNow.Ticks,
                RequestId = Guid.NewGuid()
            };
            await commandBus.PublishAsync(new CancelCodeCommand(
                AppCodeId.Create(phoneNumber, appCode.PhoneCodeHash),
                detachedRequest,
                phoneNumber,
                appCode.PhoneCodeHash));
        }

        return new TBoolTrue();
    }
}
