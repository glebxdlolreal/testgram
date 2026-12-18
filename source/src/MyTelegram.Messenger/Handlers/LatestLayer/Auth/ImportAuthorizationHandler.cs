using System.Security.Cryptography;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Auth;

/// <summary>
/// Logs in a user using a key transmitted from his native data-center.
/// Possible errors
/// Code Type Description
/// 400 AUTH_BYTES_INVALID The provided authorization is invalid.
/// 400 USER_ID_INVALID The provided user ID is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/auth.importAuthorization"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class ImportAuthorizationHandler(
    IHashHelper hashHelper,
    ICacheManager<AuthorizationCacheItem> cacheManager,
    IEventBus eventBus,
    IUserAppService userAppService,
    ILayeredService<IAuthorizationConverter> layeredService,
    IUserConverterService userConverterService,
    IPhotoAppService photoAppService,
    ILogger<ImportAuthorizationHandler> logger,
    MyTelegram.Messenger.Services.Auth.IAuthKeyBindingGuard authKeyBindingGuard,
    IOptionsMonitor<MyTelegramMessengerServerOptions>? options = null,
    IMongoDatabase? mongoDatabase = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Auth.RequestImportAuthorization, MyTelegram.Schema.Auth.IAuthorization>
{
    protected override async Task<MyTelegram.Schema.Auth.IAuthorization> HandleCoreAsync(
        IRequestInput input,
        RequestImportAuthorization obj)
    {
        if (obj.Bytes.Length == 0)
        {
            RpcErrors.RpcErrors400.AuthBytesInvalid.ThrowRpcError();
        }

        var keyBytes = SHA1.HashData(obj.Bytes.Span);
        var key = BitConverter.ToString(keyBytes).Replace("-", string.Empty);
        var cacheKey = AuthorizationCacheItem.GetCacheKey(key);
        var cachedAuthItem = await cacheManager.GetAsync(cacheKey);
        if (cachedAuthItem == null)
        {
            RpcErrors.RpcErrors400.AuthBytesInvalid.ThrowRpcError();
        }

        // Verify DC binding when exported with an explicit target DcId.
        // In single-server multi-DC deployments (where DC 1..5 are advertised in DcOptions on the same
        // host IP), accept imports for any co-located enabled DC sharing this DC's IP address while
        // still rejecting genuinely foreign or unconfigured DCs.
        var serverOptions = options?.CurrentValue;
        var thisDcId = serverOptions?.ThisDcId ?? 0;
        if (cachedAuthItem!.DcId > 0 && thisDcId > 0 && cachedAuthItem.DcId != thisDcId &&
            !IsCoLocatedVirtualDc(serverOptions, thisDcId, cachedAuthItem.DcId))
        {
            logger.LogWarning("Rejected cross-DC authorization import: expected DC {ExpectedDcId}, current DC {ThisDcId}",
                cachedAuthItem.DcId, thisDcId);
            RpcErrors.RpcErrors400.AuthBytesInvalid.ThrowRpcError();
        }

        var userId = cachedAuthItem.UserId;
        if (userId != obj.Id)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        await authKeyBindingGuard.EnsureActiveAsync(cachedAuthItem.SourcePermAuthKeyId, userId);
        await authKeyBindingGuard.EnsureAlternativeLoginAsync(input.PermAuthKeyId, userId);

        // Single-use: consume the exact Redis cacheKey so exported auth bytes cannot be replayed.
        await cacheManager.RemoveAsync(cacheKey);

        var userReadModel = await userAppService.GetAsync(userId);
        if (userReadModel == null || userReadModel.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        await authKeyBindingGuard.ClaimVerifiedOwnershipAsync(input.PermAuthKeyId, userReadModel!.UserId);
        // Publish UserSignInSuccessEvent before BindUserIdToSessionEvent so the exported
        // AccessHashKeyId is applied last and is never overwritten by a keyless sign-in event.
        await eventBus.PublishAsync(new UserSignInSuccessEvent(
            input.ReqMsgId,
            input.AuthKeyId,
            input.PermAuthKeyId,
            userReadModel!.UserId,
            PasswordState.None));
        await eventBus.PublishAsync(new BindUserIdToSessionEvent(
            userReadModel.UserId,
            input.AuthKeyId,
            input.PermAuthKeyId,
            cachedAuthItem.AccessHashKeyId));

        // Clients often bind a Media temporary auth key to this DC's permanent auth key before
        // auth.importAuthorization completes on the Generic connection. Propagate the exported
        // AccessHashKeyId to every already-bound unexpired sibling temp key so session-server
        // validates upload.getFile access hashes against the same AccessHashKeyId as the main DC.
        var siblingTempAuthKeyIds = await GetBoundSiblingTempAuthKeyIdsAsync(input.PermAuthKeyId, input.AuthKeyId);
        foreach (var siblingTempKeyId in siblingTempAuthKeyIds)
        {
            await eventBus.PublishAsync(new BindUserIdToSessionEvent(
                userReadModel.UserId,
                siblingTempKeyId,
                input.PermAuthKeyId,
                cachedAuthItem.AccessHashKeyId));
        }

        var photos = await photoAppService.GetPhotosAsync(userReadModel);
        TUser user = userConverterService.ToUser(input, userReadModel, photos);
        user.Self = true;
        return layeredService.GetConverter(input.Layer).CreateAuthorization(user);
    }

    private static bool IsCoLocatedVirtualDc(MyTelegramMessengerServerOptions? serverOptions, int thisDcId, int targetDcId)
    {
        var dcOptions = serverOptions?.DcOptions;
        if (dcOptions is not { Count: > 0 })
        {
            return false;
        }

        var thisDcIps = dcOptions
            .Where(d => d.Enabled && d.Id == thisDcId && !string.IsNullOrWhiteSpace(d.IpAddress))
            .Select(d => d.IpAddress.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (thisDcIps.Count == 0)
        {
            return false;
        }

        return dcOptions.Any(d =>
            d.Enabled &&
            d.Id == targetDcId &&
            !string.IsNullOrWhiteSpace(d.IpAddress) &&
            thisDcIps.Contains(d.IpAddress.Trim()));
    }

    private async Task<List<long>> GetBoundSiblingTempAuthKeyIdsAsync(long permAuthKeyId, long currentAuthKeyId)
    {
        if (mongoDatabase == null || permAuthKeyId == 0)
        {
            return [];
        }

        var result = new HashSet<long>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        try
        {
            var devicesCol = mongoDatabase.GetCollection<BsonDocument>("eventflow-devicereadmodel");
            var devices = await devicesCol
                .Find(Builders<BsonDocument>.Filter.Eq("PermAuthKeyId", permAuthKeyId))
                .Project(Builders<BsonDocument>.Projection.Include("TempAuthKeyId").Include("TempAuthKeyExpiresAt"))
                .ToListAsync();
            foreach (var doc in devices)
            {
                var tempKeyId = TryGetInt64(doc, "TempAuthKeyId");
                var expiresAt = TryGetInt64(doc, "TempAuthKeyExpiresAt");
                if (tempKeyId != 0 && tempKeyId != currentAuthKeyId && (expiresAt <= 0 || expiresAt > now))
                {
                    result.Add(tempKeyId);
                }
            }

            var authKeysCol = mongoDatabase.GetCollection<BsonDocument>("eventflow-authkeyreadmodel");
            var authKeyDoc = await authKeysCol
                .Find(Builders<BsonDocument>.Filter.Eq("AuthKeyId", permAuthKeyId))
                .Project(Builders<BsonDocument>.Projection.Include("_id"))
                .FirstOrDefaultAsync();
            if (authKeyDoc != null && authKeyDoc.TryGetValue("_id", out var idVal) && idVal.IsString)
            {
                var aggregateId = idVal.AsString;
                var eventsCol = mongoDatabase.GetCollection<BsonDocument>("eventflow.events");
                var events = await eventsCol
                    .Find(Builders<BsonDocument>.Filter.Eq("AggregateId", aggregateId))
                    .Project(Builders<BsonDocument>.Projection.Include("Metadata").Include("Data"))
                    .ToListAsync();
                foreach (var ev in events)
                {
                    if (!ev.TryGetValue("Metadata", out var metaVal) || !metaVal.IsString ||
                        !metaVal.AsString.Contains("BindTempAuthKeyToPermanentAuthKeyEvent", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (!ev.TryGetValue("Data", out var dataVal) || !dataVal.IsString)
                    {
                        continue;
                    }

                    using var json = JsonDocument.Parse(dataVal.AsString);
                    var root = json.RootElement;
                    if (!root.TryGetProperty("TempAuthKeyId", out var tempKeyProp) ||
                        !tempKeyProp.TryGetInt64(out var tempKeyId) ||
                        tempKeyId == 0 ||
                        tempKeyId == currentAuthKeyId)
                    {
                        continue;
                    }

                    var expiresAt = root.TryGetProperty("ExpiresAt", out var expProp) && expProp.TryGetInt64(out var exp)
                        ? exp
                        : 0L;
                    if (expiresAt <= 0 || expiresAt > now)
                    {
                        result.Add(tempKeyId);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Failed to resolve bound sibling temporary auth keys for PermAuthKeyId {PermAuthKeyId}",
                permAuthKeyId);
        }

        return [.. result];
    }

    private static long TryGetInt64(BsonDocument doc, string field)
    {
        if (!doc.TryGetValue(field, out var val) || val.IsBsonNull)
        {
            return 0;
        }

        return val.BsonType switch
        {
            BsonType.Int64 => val.AsInt64,
            BsonType.Int32 => val.AsInt32,
            BsonType.Double => (long)val.AsDouble,
            _ => 0
        };
    }
}
