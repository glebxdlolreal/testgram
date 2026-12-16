using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace MyTelegram.Services.Serializers;

public sealed class BotFatherWebSerializer : IEventDataSerializer<BotFatherWebRequest>, ITransientDependency
{
    public void Serialize(IBufferWriter<byte> writer, BotFatherWebRequest data) =>
        writer.WriteRawBytes(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(data));

    public BotFatherWebRequest Deserialize(ReadOnlyMemory<byte> buffer) =>
        System.Text.Json.JsonSerializer.Deserialize<BotFatherWebRequest>(buffer.Span) ?? throw new InvalidDataException();

    public object Deserialize(Type type, ReadOnlyMemory<byte> buffer) => Deserialize(buffer);
}

internal static class BinaryWireHelper
{
    public static int MeasureString(string? value) => 4 + (string.IsNullOrEmpty(value) ? 0 : Encoding.UTF8.GetByteCount(value));

    public static int WriteString(Span<byte> span, int offset, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            BinaryPrimitives.WriteInt32LittleEndian(span[offset..], 0);
            return offset + 4;
        }

        var byteCount = Encoding.UTF8.GetByteCount(value);
        BinaryPrimitives.WriteInt32LittleEndian(span[offset..], byteCount);
        Encoding.UTF8.GetBytes(value, span.Slice(offset + 4, byteCount));
        return offset + 4 + byteCount;
    }

    public static (string Value, int NextOffset) ReadString(ReadOnlySpan<byte> span, int offset)
    {
        var len = BinaryPrimitives.ReadInt32LittleEndian(span[offset..]);
        offset += 4;
        if (len <= 0)
        {
            return (string.Empty, offset);
        }

        var value = Encoding.UTF8.GetString(span.Slice(offset, len));
        return (value, offset + len);
    }
}

public sealed class WebPortalLoginCodeRequestedEventDataSerializer
    : IEventDataSerializer<WebPortalLoginCodeRequestedEvent>, ITransientDependency
{
    public void Serialize(IBufferWriter<byte> writer, WebPortalLoginCodeRequestedEvent data)
    {
        var size = 16 + 8
            + BinaryWireHelper.MeasureString(data.Code)
            + BinaryWireHelper.MeasureString(data.Domain)
            + BinaryWireHelper.MeasureString(data.BrandName)
            + BinaryWireHelper.MeasureString(data.PreferredLang);
        var span = writer.GetSpan(size);
        data.CorrelationId.TryWriteBytes(span[..16]);
        BinaryPrimitives.WriteInt64LittleEndian(span[16..], data.UserId);
        var offset = 24;
        offset = BinaryWireHelper.WriteString(span, offset, data.Code);
        offset = BinaryWireHelper.WriteString(span, offset, data.Domain);
        offset = BinaryWireHelper.WriteString(span, offset, data.BrandName);
        offset = BinaryWireHelper.WriteString(span, offset, data.PreferredLang);
        writer.Advance(offset);
    }

    public WebPortalLoginCodeRequestedEvent Deserialize(ReadOnlyMemory<byte> buffer)
    {
        var span = buffer.Span;
        var correlationId = new Guid(span[..16]);
        var userId = BinaryPrimitives.ReadInt64LittleEndian(span[16..]);
        var offset = 24;
        (var code, offset) = BinaryWireHelper.ReadString(span, offset);
        (var domain, offset) = BinaryWireHelper.ReadString(span, offset);
        (var brandName, offset) = BinaryWireHelper.ReadString(span, offset);
        (var preferredLang, _) = BinaryWireHelper.ReadString(span, offset);
        return new WebPortalLoginCodeRequestedEvent(correlationId, userId, code, domain, brandName, preferredLang);
    }

    public object Deserialize(Type type, ReadOnlyMemory<byte> buffer) => Deserialize(buffer);
}

public sealed class WebPortalDeleteAccountRequestedEventDataSerializer
    : IEventDataSerializer<WebPortalDeleteAccountRequestedEvent>, ITransientDependency
{
    public void Serialize(IBufferWriter<byte> writer, WebPortalDeleteAccountRequestedEvent data)
    {
        var size = 16 + 8 + BinaryWireHelper.MeasureString(data.Reason);
        var span = writer.GetSpan(size);
        data.CorrelationId.TryWriteBytes(span[..16]);
        BinaryPrimitives.WriteInt64LittleEndian(span[16..], data.UserId);
        var offset = BinaryWireHelper.WriteString(span, 24, data.Reason);
        writer.Advance(offset);
    }

    public WebPortalDeleteAccountRequestedEvent Deserialize(ReadOnlyMemory<byte> buffer)
    {
        var span = buffer.Span;
        var correlationId = new Guid(span[..16]);
        var userId = BinaryPrimitives.ReadInt64LittleEndian(span[16..]);
        (var reason, _) = BinaryWireHelper.ReadString(span, 24);
        return new WebPortalDeleteAccountRequestedEvent(correlationId, userId, reason);
    }

    public object Deserialize(Type type, ReadOnlyMemory<byte> buffer) => Deserialize(buffer);
}

public sealed class ApiAppCacheInvalidatedEventDataSerializer
    : IEventDataSerializer<ApiAppCacheInvalidatedEvent>, ITransientDependency
{
    public void Serialize(IBufferWriter<byte> writer, ApiAppCacheInvalidatedEvent data)
    {
        BinaryPrimitives.WriteInt32LittleEndian(writer.GetSpan(4), data.ApiId);
        writer.Advance(4);
    }

    public ApiAppCacheInvalidatedEvent Deserialize(ReadOnlyMemory<byte> buffer) =>
        new(BinaryPrimitives.ReadInt32LittleEndian(buffer.Span));

    public object Deserialize(Type type, ReadOnlyMemory<byte> buffer) => Deserialize(buffer);
}
