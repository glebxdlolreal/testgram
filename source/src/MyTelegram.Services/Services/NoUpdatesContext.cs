using System.Threading;

namespace MyTelegram.Services.Services;

/// <summary>
/// AsyncLocal scope used by <c>invokeWithoutUpdates</c> to suppress update pushes for the
/// executing connection during the wrapped query. Shared between <c>MyTelegram.Messenger</c>
/// handlers and <c>MyTelegram.Services</c> senders/processors.
/// </summary>
public static class NoUpdatesContext
{
    private readonly record struct ScopeState(bool Suppressed, long PermAuthKeyId, long TempAuthKeyId);

    private sealed class Scope(ScopeState previous) : IDisposable
    {
        public void Dispose()
        {
            Current.Value = previous;
        }
    }

    private static readonly AsyncLocal<ScopeState> Current = new();

    public static bool IsSuppressed => Current.Value.Suppressed;

    public static long SuppressedPermAuthKeyId => Current.Value.PermAuthKeyId;

    public static long SuppressedTempAuthKeyId => Current.Value.TempAuthKeyId;

    public static bool MatchesAuthKey(long authKeyId)
    {
        if (!Current.Value.Suppressed)
        {
            return false;
        }

        if (Current.Value.PermAuthKeyId == 0 && Current.Value.TempAuthKeyId == 0)
        {
            return true;
        }

        return (Current.Value.PermAuthKeyId != 0 && Current.Value.PermAuthKeyId == authKeyId)
               || (Current.Value.TempAuthKeyId != 0 && Current.Value.TempAuthKeyId == authKeyId);
    }

    public static IDisposable Enter(long permAuthKeyId = 0, long tempAuthKeyId = 0)
    {
        var previous = Current.Value;
        Current.Value = new ScopeState(true, permAuthKeyId, tempAuthKeyId);
        return new Scope(previous);
    }
}
