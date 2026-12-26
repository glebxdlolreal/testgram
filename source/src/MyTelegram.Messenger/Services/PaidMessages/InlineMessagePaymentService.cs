using MongoDB.Driver;
using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Services.Services;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Services.PaidMessages;

public sealed class InlineMessagePaymentService(
    IPaidMessagesPolicyService privateMessages,
    IQueryProcessor queryProcessor,
    IMongoDatabase database,
    IObjectMessageSender sender,
    IAppConfigHelper config,
    IConnectionMultiplexer redis) : ITransientDependency
{
    public async Task<long?> ChargeAsync(SendMessageInput input, long limit, Peer? savedPeer)
    {
        if (input.InputQuickReplyShortcut != null || input.ToPeer.PeerType is not (PeerType.User or PeerType.Channel))
            return null;

        var key = $"sendmsg:{input.SenderUserId}:{input.RandomId}";
        var cache = redis.GetDatabase();
        if (!await cache.StringSetAsync(key, 1, TimeSpan.FromMinutes(15), When.NotExists))
            RpcErrors.RpcErrors500.RandomIdDuplicate.ThrowRpcError();

        try
        {
            if (input.ToPeer.PeerType == PeerType.User)
                return await privateMessages.EnforceAndChargePrivateMessageAsync(input.SenderUserId, input.ToPeer.PeerId, limit);

            var (_, stars) = await MonoforumCompatibilityHelper.TryChargeMonoforumMessageAsync(
                input.SenderUserId, input.ToPeer, savedPeer, limit, queryProcessor, database, sender, config);
            return stars;
        }
        catch (RpcException)
        {
            await cache.KeyDeleteAsync(key);
            throw;
        }
    }
}
