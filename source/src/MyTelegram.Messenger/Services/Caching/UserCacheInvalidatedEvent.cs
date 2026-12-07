using System.Buffers;
using System.Buffers.Binary;

namespace MyTelegram.Messenger.Services.Caching;

/// <summary>
/// Broadcast across messenger servers when a user read model changes so every process drops its
/// cached <see cref="IUserReadModel"/> and <see cref="IUserFullReadModel"/> copies.
/// </summary>
public sealed record UserCacheInvalidatedEvent(long UserId);

public sealed class UserCacheInvalidatedEventDataSerializer
    : IEventDataSerializer<UserCacheInvalidatedEvent>, ITransientDependency
{
    public void Serialize(IBufferWriter<byte> writer, UserCacheInvalidatedEvent data)
    {
        var span = writer.GetSpan(8);
        BinaryPrimitives.WriteInt64LittleEndian(span, data.UserId);
        writer.Advance(8);
    }

    public UserCacheInvalidatedEvent Deserialize(ReadOnlyMemory<byte> buffer) =>
        new(BinaryPrimitives.ReadInt64LittleEndian(buffer.Span));

    public object Deserialize(Type type, ReadOnlyMemory<byte> buffer) => Deserialize(buffer);
}

public sealed class UserCacheInvalidatedEventHandler(IUserAppService userAppService)
    : IEventHandler<UserCacheInvalidatedEvent>, ITransientDependency
{
    public Task HandleEventAsync(UserCacheInvalidatedEvent eventData)
    {
        userAppService.InvalidateCache(eventData.UserId);
        return Task.CompletedTask;
    }
}
