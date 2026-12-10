using System.Buffers.Binary;
using MyTelegram.EventBus.RabbitMQ;
using MyTelegram.GatewayServer.Serializers;
using MyTelegram.Schema.Extensions;

namespace MyTelegram.GatewayServer.Services;

/// <summary>
/// Extracts a deterministic per-connection / per-auth-key partition key from binary RabbitMQ payloads
/// produced by session-server and auth-server so <see cref="RabbitMqEventBus"/> delivers all frames
/// for a given MTProto session in strict FIFO order without global serialization.
/// </summary>
public sealed class GatewayRabbitMqPartitionKeyResolver : IRabbitMqPartitionKeyResolver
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
                case nameof(EncryptedMessageResponse):
                case nameof(QuickAckEvent):
                case nameof(TransportErrorEvent):
                case nameof(AuthKeyNotFoundEvent):
                    if (body.Length >= 8)
                    {
                        var authKeyId = BinaryPrimitives.ReadInt64LittleEndian(body.Span);
                        return authKeyId != 0 ? authKeyId : null;
                    }

                    return null;

                case nameof(PingTimeoutEvent):
                {
                    var buffer = body;
                    var connectionId = buffer.ReadString2();
                    if (buffer.Length >= 8)
                    {
                        var authKeyId = buffer.ReadInt64();
                        if (authKeyId != 0)
                        {
                            return authKeyId;
                        }
                    }

                    return HashConnectionId(connectionId);
                }

                case nameof(UnencryptedMessageResponse):
                {
                    var buffer = body;
                    if (buffer.Length < 8)
                    {
                        return null;
                    }

                    var authKeyId = buffer.ReadInt64();
                    if (authKeyId != 0)
                    {
                        return authKeyId;
                    }

                    _ = buffer.ReadMemory();
                    var connectionId = buffer.ReadString2();
                    return HashConnectionId(connectionId);
                }

                case nameof(AuthKeyCreatedIntegrationEvent):
                {
                    var buffer = body;
                    var connectionId = buffer.ReadString2();
                    return HashConnectionId(connectionId);
                }

                default:
                    return null;
            }
        }
        catch
        {
            return null;
        }
    }

    private static long? HashConnectionId(string? connectionId)
    {
        if (string.IsNullOrEmpty(connectionId))
        {
            return null;
        }

        return StringComparer.Ordinal.GetHashCode(connectionId);
    }
}
