namespace MyTelegram.Core;

/// <summary>
/// Computes elapsed milliseconds from a <see cref="RequestInfo.Date"/> value that may be stored
/// either as Unix seconds (10 digits) or Unix milliseconds (13 digits), ignoring unset (<c>&lt;= 0</c>) timestamps.
/// </summary>
public static class RequestTimingHelper
{
    private const long SecondsThreshold = 100_000_000_000L;

    public static long? GetElapsedMilliseconds(long requestDate, long? nowMilliseconds = null)
    {
        if (requestDate <= 0)
        {
            return null;
        }

        var requestDateMs = requestDate < SecondsThreshold
            ? requestDate * 1000L
            : requestDate;
        var now = nowMilliseconds ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var elapsed = now - requestDateMs;
        return elapsed >= 0 ? elapsed : 0;
    }
}
