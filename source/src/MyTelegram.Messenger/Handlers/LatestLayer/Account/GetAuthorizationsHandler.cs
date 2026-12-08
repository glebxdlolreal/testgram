using MyTelegram.Messenger.Services.ApiApps;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;
/// <summary>
/// Get logged-in sessions
/// <para><c>See <a href="https://corefork.telegram.org/method/account.getAuthorizations"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetAuthorizationsHandler(
    IQueryProcessor queryProcessor,
    ILayeredService<IAuthorizationConverter> layeredService,
    IAuthorizationTtlStore authorizationTtlStore,
    IApiAppService apiAppService) : RpcResultObjectHandler<Schema.Account.RequestGetAuthorizations, Schema.Account.IAuthorizations>
{
    protected override async Task<Schema.Account.IAuthorizations> HandleCoreAsync(IRequestInput input, Schema.Account.RequestGetAuthorizations obj)
    {
        var deviceReadModelList = await queryProcessor.ProcessAsync(new GetDeviceByUserIdQuery(input.UserId));
        foreach (var apiId in deviceReadModelList.Select(p => p.ApiId).Where(id => id > 0).Distinct())
        {
            if (!apiAppService.TryGetCached(apiId, out _))
            {
                await apiAppService.GetByApiIdAsync(apiId);
            }
        }

        var ttlDays = await authorizationTtlStore.GetTtlDaysAsync(input.UserId);
        var r = layeredService.GetConverter(input.Layer).ToAuthorizations(deviceReadModelList, input.PermAuthKeyId);
        return new TAuthorizations
        {
            AuthorizationTtlDays = ttlDays,
            Authorizations = [..r]
        };
    }
}