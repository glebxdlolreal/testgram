using System.Threading;

namespace MyTelegram.Messenger.Services;

internal sealed record TakeoutSessionScope(
    long TakeoutId,
    bool Contacts = false,
    bool MessageUsers = false,
    bool MessageChats = false,
    bool MessageMegagroups = false,
    bool MessageChannels = false,
    bool Files = false,
    long FileMaxSize = 0)
{
    /// <summary>
    /// True when the caller explicitly requested at least one chat/message category flag on
    /// <c>account.initTakeoutSession</c>.
    /// </summary>
    public bool HasAnyMessageTypeFilter =>
        MessageUsers || MessageChats || MessageMegagroups || MessageChannels;
}

internal static class TakeoutContext
{
    private sealed class Scope(TakeoutSessionScope? previous) : IDisposable
    {
        public void Dispose()
        {
            Current.Value = previous;
        }
    }

    private static readonly AsyncLocal<TakeoutSessionScope?> Current = new();

    public static TakeoutSessionScope? CurrentSession => Current.Value;

    public static IDisposable Enter(TakeoutSessionScope scope)
    {
        var previous = Current.Value;
        Current.Value = scope;
        return new Scope(previous);
    }
}
