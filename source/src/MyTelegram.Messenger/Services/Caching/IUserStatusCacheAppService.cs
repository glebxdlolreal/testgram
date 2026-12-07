namespace MyTelegram.Messenger.Services.Caching;

public interface IUserStatusCacheAppService
{
    IUserStatus GetUserStatus(long userId);

    /// <summary>
    /// Records the presence ping. Returns whether the status other users see actually changed —
    /// clients re-send <c>account.updateStatus</c> every minute or so, and only a real change is
    /// worth an <c>updateUserStatus</c> to every contact.
    /// </summary>
    bool UpdateStatus(long userId,
        bool online);

    /// <summary>
    /// Applies a presence update replicated from another messenger server process without re-persisting
    /// or re-broadcasting it.
    /// </summary>
    void ApplyRemoteStatus(long userId, DateTime lastOnlineUtc, bool online);

    Task LoadFromDatabaseAsync();
}