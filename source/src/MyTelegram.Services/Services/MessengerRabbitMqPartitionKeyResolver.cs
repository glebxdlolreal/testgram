using System.Buffers.Binary;
using MyTelegram.EventBus.RabbitMQ;
using MyTelegram.Schema.Extensions;
using MyTelegram.Services.Serializers;

namespace MyTelegram.Services.Services;

/// <summary>
/// Extracts a deterministic per-session / per-user partition key from inbound RabbitMQ event payloads
/// (such as <see cref="MessengerCommandDataReceivedEvent"/> and <see cref="MessengerQueryDataReceivedEvent"/>
/// emitted by session-server) so <see cref="RabbitMqEventBus"/> preserves FIFO ordering per client session.
/// </summary>
public sealed class MessengerRabbitMqPartitionKeyResolver : IRabbitMqPartitionKeyResolver
{
    public long? ResolvePartitionKey(string routingKey, ReadOnlyMemory<byte> body)
    {
        if (body.IsEmpty)
        {
            return null;
        }

        try
        {
            switch (routingKey)
            {
                case nameof(MessengerCommandDataReceivedEvent):
                case nameof(MessengerQueryDataReceivedEvent):
                case nameof(StickerDataReceivedEvent):
                    return TryReadDataReceivedPartitionKey(body);

                case nameof(UserIsOnlineEvent):
                    if (body.Length >= 24)
                    {
                        var userId = BinaryPrimitives.ReadInt64LittleEndian(body.Span);
                        var permAuthKeyId = BinaryPrimitives.ReadInt64LittleEndian(body.Span.Slice(16, 8));
                        return permAuthKeyId != 0 ? permAuthKeyId : (userId != 0 ? userId : null);
                    }

                    return null;

                default:
                    return null;
            }
        }
        catch
        {
            return null;
        }
    }

    private static long? TryReadDataReceivedPartitionKey(ReadOnlyMemory<byte> body)
    {
        var buffer = body;
        _ = buffer.ReadString2(); // ConnectionId
        // ConnectionType(1) + RequestId(16) + ObjectId(4) = 21 bytes before UserId(8) + ReqMsgId(8) + SeqNumber(4) + AuthKeyId(8) + PermAuthKeyId(8)
        const int fixedHeaderSize = 1 + 16 + 4 + 8 + 8 + 4 + 8 + 8;
        if (buffer.Length < fixedHeaderSize)
        {
            return null;
        }

        var span = buffer.Span;
        var userId = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(21, 8));
        var authKeyId = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(41, 8));
        var permAuthKeyId = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(49, 8));

        if (permAuthKeyId != 0)
        {
            return permAuthKeyId;
        }

        if (authKeyId != 0)
        {
            return authKeyId;
        }

        return userId != 0 ? userId : null;
    }
}
