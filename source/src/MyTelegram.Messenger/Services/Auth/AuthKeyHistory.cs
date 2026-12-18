using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.Device;

namespace MyTelegram.Messenger.Services.Auth;

/// <summary>Shared ownership evidence rules for live login and offline discovery.</summary>
public static class AuthKeyHistory
{
    public static readonly FilterDefinition<BsonDocument> BindingFilter =
        Builders<BsonDocument>.Filter.Regex("Metadata", new BsonRegularExpression(
            "\"event_name\"\\s*:\\s*\"(DeviceCreatedEvent|BindUidToDeviceEvent|BindUserIdToAuthKeyEvent)\""));

    public static readonly ProjectionDefinition<BsonDocument> Projection =
        Builders<BsonDocument>.Projection.Include("AggregateId").Include("Metadata").Include("Data");

    public static bool TryRead(BsonDocument row, out long key, out long user)
    {
        key = user = 0;
        try
        {
            if (row.GetValue("Metadata", BsonNull.Value) is not BsonString metadata ||
                row.GetValue("AggregateId", BsonNull.Value) is not BsonString id) return false;
            var name = BsonDocument.Parse(metadata.Value).GetValue("event_name", "").AsString;
            var raw = row.GetValue("Data", BsonNull.Value);
            var data = raw is BsonString json ? BsonDocument.Parse(json.Value) : raw as BsonDocument;
            if (data == null || !TryReadLong(data, "PermAuthKeyId", out key) || key == 0) return false;
            if (name is "DeviceCreatedEvent" or "BindUidToDeviceEvent")
            {
                if (id.Value != DeviceId.Create(key).Value) return false;
            }
            else if (name != "BindUserIdToAuthKeyEvent") return false;

            // EventFlow omits default values on anonymous device creation.
            if (name == "DeviceCreatedEvent" && !data.Contains("UserId")) return true;
            return TryReadLong(data, "UserId", out user) &&
                   (user > 0 || user == 0 && name == "DeviceCreatedEvent");
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException or EndOfStreamException)
        {
            return false;
        }
    }

    public static bool TryReadLong(BsonDocument row, string field, out long value)
    {
        value = 0;
        if (!row.TryGetValue(field, out var raw)) return false;
        if (raw.IsInt32 || raw.IsInt64)
        {
            value = raw.ToInt64();
            return true;
        }

        // A rounded double cannot identify a 64-bit key.
        if (!raw.IsDouble || !(Math.Abs(raw.AsDouble) < 9007199254740992d) ||
            raw.AsDouble != Math.Truncate(raw.AsDouble)) return false;
        value = (long)raw.AsDouble;
        return true;
    }
}
