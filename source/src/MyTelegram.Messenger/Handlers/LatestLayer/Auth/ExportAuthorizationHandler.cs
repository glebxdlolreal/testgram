using System.Security.Cryptography;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

/// <summary>
/// Returns data for copying authorization to another data-center.
/// Possible errors
/// Code Type Description
/// 400 DC_ID_INVALID The provided DC ID is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/auth.exportAuthorization"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ExportAuthorizationHandler(
    IOptions<MyTelegramMessengerServerOptions> options,
    IRandomHelper randomHelper,
    IHashHelper hashHelper,
    ILogger<ExportAuthorizationHandler> logger,
    ICacheManager<AuthorizationCacheItem> cacheManager,
    MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard authKeyBindingGuard)
    : RpcResultObjectHandler<MyTelegram.Schema.Auth.RequestExportAuthorization, MyTelegram.Schema.Auth.IExportedAuthorization>
{
    private const int ExportTtlSeconds = 600;

    protected override async Task<IExportedAuthorization> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Auth.RequestExportAuthorization obj)
    {
        var dataCenter = options.Value.DcOptions.FirstOrDefault(p => p.Enabled && p.Id == obj.DcId);
        if (dataCenter == null)
        {
            RpcErrors.RpcErrors400.DcIdInvalid.ThrowRpcError();
        }

        await authKeyBindingGuard.EnsureActiveAsync(input.PermAuthKeyId, input.UserId);
        var bytes = RandomNumberGenerator.GetBytes(128);
        var keyBytes = SHA1.HashData(bytes);
        var key = BitConverter.ToString(keyBytes).Replace("-", string.Empty);
        var cacheKey = AuthorizationCacheItem.GetCacheKey(key);
        var cacheItem = new AuthorizationCacheItem(input.UserId, input.AccessHashKeyId, obj.DcId, input.PermAuthKeyId);
        await cacheManager.SetAsync(cacheKey, cacheItem, ExportTtlSeconds);

        logger.LogDebug("Exported authorization for user {UserId} targeting DC {DcId}", input.UserId, obj.DcId);

        return new TExportedAuthorization
        {
            Bytes = bytes,
            Id = input.UserId
        };
    }
}
