using MongoDB.Bson;

namespace MyTelegram.Messenger.Services.Feed;

internal static class FeedBsonValues
{
    private const double MaxSafeInteger = 9_007_199_254_740_991d;

    public static bool TryGetInt64(BsonValue value, out long result)
    {
        if (value.IsInt32)
        {
            result = value.AsInt32;
            return true;
        }
        if (value.IsInt64)
        {
            result = value.AsInt64;
            return true;
        }
        if (value.IsDouble)
        {
            var number = value.AsDouble;
            if (double.IsFinite(number) && Math.Truncate(number) == number && Math.Abs(number) <= MaxSafeInteger)
            {
                result = (long)number;
                return true;
            }
        }

        result = default;
        return false;
    }

    public static bool TryGetInt32(BsonValue value, out int result)
    {
        if (TryGetInt64(value, out var number) && number is >= int.MinValue and <= int.MaxValue)
        {
            result = (int)number;
            return true;
        }

        result = default;
        return false;
    }
}
