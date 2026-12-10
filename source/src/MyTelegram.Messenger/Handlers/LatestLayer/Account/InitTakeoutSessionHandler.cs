using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Options;
using System.Security.Cryptography;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Initialize a <a href="https://corefork.telegram.org/api/takeout">takeout session, see here » for more info</a>.
/// Possible errors
/// Code Type Description
/// 420 TAKEOUT_INIT_DELAY_%d Sorry, for security reasons, you will be able to begin downloading your data in %d seconds. We have notified all your devices about the export request to make sure it's authorized and to give you time to react if it's not.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.initTakeoutSession"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class InitTakeoutSessionHandler(
    IMongoDatabase mongoDatabase,
    IQueryProcessor queryProcessor,
    IOptionsMonitor<TakeoutOptions>? takeoutOptions = null,
    ICacheManager<TakeoutCacheItem>? takeoutCacheManager = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestInitTakeoutSession, MyTelegram.Schema.Account.ITakeout>
{
    private const string SessionsCollection = "takeout_sessions";
    private const string DelaysCollection = "takeout_init_delays";

    protected override async Task<MyTelegram.Schema.Account.ITakeout> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestInitTakeoutSession obj)
    {
        if (obj.FileMaxSize is < 0)
        {
            RpcErrors.RpcErrors400.InputConstructorInvalid.ThrowRpcError();
        }

        var options = takeoutOptions?.CurrentValue ?? new TakeoutOptions();
        await EnforceInitDelayIfConfiguredAsync(input, options);

        var id = CreateTakeoutId();
        var ttlDays = options.SessionTtlDays > 0 ? options.SessionTtlDays : 7;
        var expiresAt = DateTime.UtcNow.AddDays(ttlDays);
        var sessions = mongoDatabase.GetCollection<BsonDocument>(SessionsCollection);

        // Starting a new takeout session supersedes any previously active session for the same user,
        // so stale takeout IDs immediately return 400 TAKEOUT_INVALID.
        await sessions.UpdateManyAsync(
            Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("UserId", input.UserId),
                Builders<BsonDocument>.Filter.Eq("Active", true)),
            Builders<BsonDocument>.Update
                .Set("Active", false)
                .Set("ReplacedAt", DateTime.UtcNow));

        await sessions.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", id),
            new BsonDocument
            {
                ["_id"] = id,
                ["UserId"] = input.UserId,
                ["PermAuthKeyId"] = input.PermAuthKeyId,
                ["Contacts"] = obj.Contacts,
                ["MessageUsers"] = obj.MessageUsers,
                ["MessageChats"] = obj.MessageChats,
                ["MessageMegagroups"] = obj.MessageMegagroups,
                ["MessageChannels"] = obj.MessageChannels,
                ["Files"] = obj.Files,
                ["FileMaxSize"] = obj.FileMaxSize ?? 0L,
                ["Date"] = CurrentDate,
                ["ExpiresAt"] = expiresAt,
                ["Active"] = true,
            },
            new ReplaceOptions { IsUpsert = true });

        if (takeoutCacheManager != null)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await takeoutCacheManager.SetAsync(
                TakeoutCacheItem.GetCacheKey(input.UserId),
                new TakeoutCacheItem(
                    obj.Contacts,
                    obj.MessageUsers,
                    obj.MessageChats,
                    obj.MessageMegagroups,
                    obj.MessageChannels,
                    obj.Files,
                    obj.FileMaxSize,
                    id,
                    input.UserId,
                    now,
                    now),
                TakeoutCacheItem.IdleTimeoutSeconds);
        }

        return new TTakeout { Id = id };
    }

    private async Task EnforceInitDelayIfConfiguredAsync(IRequestInput input, TakeoutOptions options)
    {
        if (options.InitDelaySeconds <= 0)
        {
            return;
        }

        var devices = await queryProcessor.ProcessAsync(new GetDeviceByUserIdQuery(input.UserId));
        var activeDevices = devices.Where(d => d.IsActive).ToList();
        if (activeDevices.Count <= 1)
        {
            return;
        }

        var currentDevice = activeDevices.FirstOrDefault(d => d.PermAuthKeyId == input.PermAuthKeyId);
        if (currentDevice == null)
        {
            return;
        }

        var freshnessThreshold = options.SessionFreshnessSeconds > 0 ? options.SessionFreshnessSeconds : 86400;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sessionAge = now - currentDevice.DateCreated;
        if (sessionAge >= freshnessThreshold)
        {
            return;
        }

        var delays = mongoDatabase.GetCollection<BsonDocument>(DelaysCollection);
        var delayFilter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("UserId", input.UserId),
            Builders<BsonDocument>.Filter.Eq("PermAuthKeyId", input.PermAuthKeyId));
        var existing = await delays.Find(delayFilter).FirstOrDefaultAsync();

        if (existing != null && existing.TryGetValue("AvailableAt", out var availableVal))
        {
            var availableAt = ReadInt64(availableVal);
            if (now >= availableAt)
            {
                await delays.DeleteOneAsync(delayFilter);
                return;
            }

            var remaining = (int)Math.Clamp(availableAt - now, 1, int.MaxValue);
            RpcErrors.RpcErrors420.TakeoutInitDelayX.ThrowRpcError(remaining);
        }

        var newAvailableAt = now + options.InitDelaySeconds;
        await delays.ReplaceOneAsync(
            delayFilter,
            new BsonDocument
            {
                ["UserId"] = input.UserId,
                ["PermAuthKeyId"] = input.PermAuthKeyId,
                ["RequestedAt"] = now,
                ["AvailableAt"] = newAvailableAt,
            },
            new ReplaceOptions { IsUpsert = true });

        RpcErrors.RpcErrors420.TakeoutInitDelayX.ThrowRpcError(options.InitDelaySeconds);
    }

    private static long ReadInt64(BsonValue value) => value.BsonType switch
    {
        BsonType.Int64 => value.AsInt64,
        BsonType.Int32 => value.AsInt32,
        BsonType.Double => (long)value.AsDouble,
        _ => 0L
    };

    private static long CreateTakeoutId()
    {
        var bytes = RandomNumberGenerator.GetBytes(sizeof(long));
        var id = BitConverter.ToInt64(bytes) & long.MaxValue;
        return id == 0 ? 1 : id;
    }
}
