using System.Buffers;
using System.Buffers.Binary;
using MyTelegram.Messenger.Services.Boosts;

namespace MyTelegram.Messenger.Services.Caching;

/// <summary>
/// Broadcast across messenger servers when a channel read model changes on a server that does not
/// forward EventFlow domain events to the other server (for example <c>channels.updatePaidMessagesPrice</c>
/// routed to QueryServer), so every process drops its cached <see cref="IChannelReadModel"/> copy.
/// </summary>
public sealed record ChannelCacheInvalidatedEvent(long ChannelId);

public sealed class ChannelCacheInvalidatedEventDataSerializer
    : IEventDataSerializer<ChannelCacheInvalidatedEvent>, ITransientDependency
{
    public void Serialize(IBufferWriter<byte> writer, ChannelCacheInvalidatedEvent data)
    {
        var span = writer.GetSpan(8);
        BinaryPrimitives.WriteInt64LittleEndian(span, data.ChannelId);
        writer.Advance(8);
    }

    public ChannelCacheInvalidatedEvent Deserialize(ReadOnlyMemory<byte> buffer) =>
        new(BinaryPrimitives.ReadInt64LittleEndian(buffer.Span));

    public object Deserialize(Type type, ReadOnlyMemory<byte> buffer) => Deserialize(buffer);
}

public sealed class ChannelCacheInvalidatedEventHandler(
    IChannelAppService channelAppService,
    IChannelBoostLevelCache channelBoostLevelCache)
    : IEventHandler<ChannelCacheInvalidatedEvent>, ITransientDependency
{
    public Task HandleEventAsync(ChannelCacheInvalidatedEvent eventData)
    {
        channelAppService.InvalidateCache(eventData.ChannelId);
        channelBoostLevelCache.Invalidate(eventData.ChannelId);
        return Task.CompletedTask;
    }
}
