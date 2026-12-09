namespace MyTelegram.Messenger.Services;

/// <summary>
/// Facade over <see cref="MyTelegram.Services.Services.NoUpdatesContext"/> kept in
/// <c>MyTelegram.Messenger.Services</c> for internal callers and reflection-based tests.
/// </summary>
internal static class NoUpdatesContext
{
    public static bool IsSuppressed => MyTelegram.Services.Services.NoUpdatesContext.IsSuppressed;

    public static IDisposable Enter(long permAuthKeyId = 0, long tempAuthKeyId = 0)
        => MyTelegram.Services.Services.NoUpdatesContext.Enter(permAuthKeyId, tempAuthKeyId);
}
