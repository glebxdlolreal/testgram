using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Takeout;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Terminate a <a href="https://corefork.telegram.org/api/takeout">takeout session, see here » for more info</a>.
/// Possible errors
/// Code Type Description
/// 403 TAKEOUT_REQUIRED A <a href="https://corefork.telegram.org/api/takeout">takeout</a> session needs to be initialized first, <a href="https://corefork.telegram.org/api/takeout">see here » for more info</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.finishTakeoutSession"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class FinishTakeoutSessionHandler(
    IMongoDatabase mongoDatabase,
    ITakeoutOtherDataService? takeoutOtherDataService = null,
    ICacheManager<TakeoutCacheItem>? takeoutCacheManager = null,
    ITakeoutSessionResolver? takeoutSessionResolver = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestFinishTakeoutSession, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Account.RequestFinishTakeoutSession obj)
    {
        var session = TakeoutContext.CurrentSession;
        if (session == null && input.TakeoutId > 0)
        {
            session = takeoutSessionResolver != null
                ? await takeoutSessionResolver.ResolveAsync(input)
                : await TakeoutSessionResolver.LoadFromMongoAsync(mongoDatabase, input.UserId, input.TakeoutId);
            if (session == null)
            {
                RpcErrors.RpcErrors400.TakeoutInvalid.ThrowRpcError();
            }
        }

        if (session == null)
        {
            RpcErrors.RpcErrors403.TakeoutRequired.ThrowRpcError();
        }

        var result = await mongoDatabase.GetCollection<BsonDocument>("takeout_sessions").UpdateOneAsync(
            Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("_id", session!.TakeoutId),
                Builders<BsonDocument>.Filter.Eq("UserId", input.UserId),
                Builders<BsonDocument>.Filter.Eq("Active", true)),
            Builders<BsonDocument>.Update
                .Set("Active", false)
                .Set("Success", obj.Success)
                .Set("FinishedAt", DateTime.UtcNow));

        if (result.MatchedCount == 0)
        {
            RpcErrors.RpcErrors400.TakeoutInvalid.ThrowRpcError();
        }

        takeoutOtherDataService?.Invalidate(input.UserId, session.TakeoutId);
        if (takeoutCacheManager != null)
        {
            await takeoutCacheManager.RemoveAsync(TakeoutCacheItem.GetCacheKey(input.UserId));
        }

        return new TBoolTrue();
    }
}
