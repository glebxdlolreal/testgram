using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Widgets;

internal static class ProfileWidgetStore
{
    internal const string CollectionName = "bot_profile_widgets";
    internal const int DefaultPeriod = 30;
    internal const int MinPeriod = 5;
    internal const int MaxPeriod = 3600;

    internal static long Hash(string? value)
    {
        if (string.IsNullOrEmpty(value)) return 0;
        var bytes = new UTF8Encoding(false, true).GetBytes(value);
        return BinaryPrimitives.ReadInt64LittleEndian(SHA256.HashData(bytes));
    }

    internal static int ReadPeriod(BsonDocument document)
    {
        if (!document.TryGetValue("public_data_period", out var value) || !value.IsNumeric)
            return DefaultPeriod;
        return Math.Clamp(value.ToInt32(), MinPeriod, MaxPeriod);
    }

    internal static string? ReadString(BsonDocument document, string field)
    {
        return document.TryGetValue(field, out var value) && value.IsString ? value.AsString : null;
    }

    internal static FilterDefinition<BsonDocument> BotFilter(long botId) =>
        Builders<BsonDocument>.Filter.Eq("_id", botId);

    internal static FilterDefinition<BsonDocument> ChatFilter(long botId, long userId) =>
        Builders<BsonDocument>.Filter.Eq("_id", $"{botId}:{userId}") &
        Builders<BsonDocument>.Filter.Eq("bot_user_id", botId) &
        Builders<BsonDocument>.Filter.Eq("user_id", userId);
}
