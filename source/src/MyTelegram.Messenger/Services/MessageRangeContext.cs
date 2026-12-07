using System.Threading;

namespace MyTelegram.Messenger.Services;

/// <summary>
/// Active message ID range scope established by <c>invokeWithMessagesRange</c>
/// (<see href="https://corefork.telegram.org/api/takeout#split-ranges" />).
/// Bounds are inclusive (<c>MinId &lt;= message_id &lt;= MaxId</c>) and apply to the caller's
/// personal mailbox (private chats, Saved Messages, basic groups), never to channel-local IDs.
/// </summary>
internal sealed record MessageRangeScope(int MinId, int MaxId)
{
    public bool IsFullRange => MinId <= 1 && (MaxId <= 0 || MaxId == int.MaxValue);

    public bool Contains(int messageId) =>
        messageId >= MinId && (MaxId <= 0 || messageId <= MaxId);
}

internal static class MessageRangeContext
{
    private sealed class Scope(MessageRangeScope? previous) : IDisposable
    {
        public void Dispose()
        {
            Current.Value = previous;
        }
    }

    private static readonly AsyncLocal<MessageRangeScope?> Current = new();

    public static MessageRangeScope? CurrentRange => Current.Value;

    public static IDisposable Enter(MessageRangeScope scope)
    {
        var previous = Current.Value;
        Current.Value = scope;
        return new Scope(previous);
    }
}
