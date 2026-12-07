using System.Buffers;
using System.Buffers.Binary;

namespace MyTelegram.Messenger.Services.Caching;

/// <summary>
/// Replicates <c>account.updateStatus</c> presence updates across messenger processes so
/// <see cref="IUserStatusCacheAppService"/> serves fresh presence on both CommandServer and QueryServer.
/// </summary>
public sealed record UserStatusSyncEvent(long UserId, long LastOnlineUtcTicks, bool Online);

public sealed class UserStatusSyncEventDataSerializer
    : IEventDataSerializer<UserStatusSyncEvent>, ITransientDependency
{
    public void Serialize(IBufferWriter<byte> writer, UserStatusSyncEvent data)
    {
        var span = writer.GetSpan(17);
        BinaryPrimitives.WriteInt64LittleEndian(span, data.UserId);
        BinaryPrimitives.WriteInt64LittleEndian(span[8..], data.LastOnlineUtcTicks);
        span[16] = data.Online ? (byte)1 : (byte)0;
        writer.Advance(17);
    }

    public UserStatusSyncEvent Deserialize(ReadOnlyMemory<byte> buffer)
    {
        var span = buffer.Span;
        return new UserStatusSyncEvent(
            BinaryPrimitives.ReadInt64LittleEndian(span),
            BinaryPrimitives.ReadInt64LittleEndian(span[8..]),
            span[16] != 0);
    }

    public object Deserialize(Type type, ReadOnlyMemory<byte> buffer) => Deserialize(buffer);
}

public sealed class UserStatusSyncEventHandler(IUserStatusCacheAppService userStatusCacheAppService)
    : IEventHandler<UserStatusSyncEvent>, ITransientDependency
{
    public Task HandleEventAsync(UserStatusSyncEvent eventData)
    {
        userStatusCacheAppService.ApplyRemoteStatus(
            eventData.UserId,
            new DateTime(eventData.LastOnlineUtcTicks, DateTimeKind.Utc),
            eventData.Online);
        return Task.CompletedTask;
    }
}
