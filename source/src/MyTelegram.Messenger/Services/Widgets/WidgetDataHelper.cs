using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Widgets;

internal static class WidgetDataHelper
{
    internal const string SharedWidgetsCollection = "bot_shared_widgets";
    internal const int DefaultPeriod = 30;
    internal const int MinPeriod = 5;
    internal const int MaxPeriod = 3600;
    internal const int MaxDataBytes = 1024;

    internal static (string? Value, long? Hash) Validate(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return (null, null);
        }

        if (value.Contains('\0')) WidgetExtraRpcErrors.InputMediaWidgetDataInvalid.ThrowRpcError();

        byte[] bytes;
        try
        {
            bytes = new UTF8Encoding(false, true).GetBytes(value);
        }
        catch (EncoderFallbackException)
        {
            WidgetExtraRpcErrors.InputMediaWidgetDataInvalid.ThrowRpcError();
            throw;
        }

        if (bytes.Length > MaxDataBytes)
        {
            WidgetExtraRpcErrors.InputMediaWidgetDataTooLarge.ThrowRpcError();
        }

        var digest = SHA256.HashData(bytes);
        return (value, BinaryPrimitives.ReadInt64LittleEndian(digest));
    }

    internal static int ReadInt32(BsonDocument document, string field, int fallback = 0)
    {
        if (!document.TryGetValue(field, out var value)) return fallback;
        return value.BsonType switch
        {
            BsonType.Int32 => value.AsInt32,
            BsonType.Int64 => checked((int)value.AsInt64),
            BsonType.Double => checked((int)value.AsDouble),
            _ => fallback
        };
    }

    internal static long ReadInt64(BsonDocument document, string field, long fallback = 0)
    {
        if (!document.TryGetValue(field, out var value)) return fallback;
        return value.BsonType switch
        {
            BsonType.Int32 => value.AsInt32,
            BsonType.Int64 => value.AsInt64,
            BsonType.Double => checked((long)value.AsDouble),
            _ => fallback
        };
    }

    internal static string? ReadString(BsonDocument document, string field)
    {
        return document.TryGetValue(field, out var value) && value.IsString ? value.AsString : null;
    }
}
