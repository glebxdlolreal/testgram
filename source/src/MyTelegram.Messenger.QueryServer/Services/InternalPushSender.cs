using System.Globalization;
using MyTelegram.ReadModel;
using MyTelegram.Schema.Extensions;
using StackExchange.Redis;

namespace MyTelegram.Messenger.QueryServer.Services;

public sealed class InternalPushSender(IQueryProcessor queries, IConnectionMultiplexer redis, IEventBus events)
    : IPushInternalSender, ITransientDependency
{
    public async Task<PushSendOutcome> SendAsync(IPushDeviceReadModel device, string base64Payload)
    {
        if (device.TokenType != PushTokenType.InternalPush || device.PermAuthKeyId == 0 || device.UserId == 0 ||
            !ulong.TryParse(device.Token, NumberStyles.None, CultureInfo.InvariantCulture, out var token) || token == 0)
            return PushSendOutcome.PermanentFailure;

        var owner = await queries.ProcessAsync(new GetDeviceByAuthKeyIdQuery(device.PermAuthKeyId));
        if (owner is not { IsActive: true } || owner.UserId != device.UserId || owner.PermAuthKeyId != device.PermAuthKeyId)
            return PushSendOutcome.NoConnection;

        var session = unchecked((long)token);
        var db = redis.GetDatabase();
        foreach (var key in new[] { owner.TempAuthKeyId, owner.PermAuthKeyId }.Distinct())
        {
            if (key == 0) continue;
            var connection = await db.StringGetAsync(InternalPushRoute.Key(key, session));
            if (connection.IsNullOrEmpty) continue;
            // This is an unsolicited TL object, never a response to a client's RPC. Let
            // session-server assign the wire message ID, seq_no and encryption as usual.
            await events.PublishAsync(new DataResultResponseReceivedEvent(connection.ToString(),
                owner.PermAuthKeyId, key, session, 0, new TUpdatesTooLong().ToBytes()), key);
            return PushSendOutcome.Queued;
        }
        return PushSendOutcome.NoConnection;
    }
}

public interface IPushInternalSender
{
    Task<PushSendOutcome> SendAsync(IPushDeviceReadModel device, string base64Payload);
}
