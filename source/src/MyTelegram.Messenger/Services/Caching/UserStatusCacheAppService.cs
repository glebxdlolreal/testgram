using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Caching;

/// <summary>
/// Documents are created by field level upserts, so MongoDB gives them a generated <c>_id</c> this
/// class does not map. Readers that deserialize into it - account deletion checking whether an
/// account is still in use - would otherwise fail on that element.
/// </summary>
[MongoDB.Bson.Serialization.Attributes.BsonIgnoreExtraElements]
public class UserStatusMongoModel
{
    public long UserId { get; set; }
    public DateTime LastOnline { get; set; }

    /// <summary>
    /// Last reported presence. The in-memory cache lives inside a single process, so background work in
    /// other services (the scheduled message sender waiting for a user to come online) reads it here.
    /// </summary>
    public bool Online { get; set; }
}

public class UserStatusCacheAppService(
    IInMemoryRepository<UserStatus, long> inMemoryRepository,
    IMongoDatabase mongoDatabase,
    IEventBus? eventBus = null)
    : IUserStatusCacheAppService, ISingletonDependency
{
    private IMongoCollection<UserStatusMongoModel> Collection =>
        mongoDatabase.GetCollection<UserStatusMongoModel>("user_status");

    public IUserStatus GetUserStatus(long userId)
    {
        var status = inMemoryRepository.Find(userId);
        if (status == null) return new TUserStatusEmpty();
        return GetUserStatus(status.LastUpdateDate, status.Online);
    }

    public bool UpdateStatus(long userId, bool online)
    {
        var item = inMemoryRepository.Find(userId);
        var previous = item == null ? null : GetUserStatus(item.LastUpdateDate, item.Online);

        if (item == null)
        {
            item = new UserStatus(userId, online);
            inMemoryRepository.Insert(userId, item);
        }
        else
        {
            item.UpdateStatus(online);
        }

        // Only the constructor matters: an online user re-pinging shifts `expires` by a minute, which
        // no client renders differently, but going online/offline or ageing out of the online window
        // does change what everybody else sees.
        var changed = previous == null ||
                      previous.GetType() != GetUserStatus(item.LastUpdateDate, item.Online).GetType();

        // Persist to MongoDB
        _ = Collection.UpdateOneAsync(
            Builders<UserStatusMongoModel>.Filter.Eq(x => x.UserId, userId),
            Builders<UserStatusMongoModel>.Update
                .Set(x => x.LastOnline, item.LastUpdateDate)
                .Set(x => x.Online, online),
            new UpdateOptions { IsUpsert = true });

        // Replicate to peer messenger processes so CommandServer and QueryServer stay aligned.
        if (eventBus != null)
        {
            _ = eventBus.PublishAsync(new UserStatusSyncEvent(userId, item.LastUpdateDate.Ticks, online));
        }

        return changed;
    }

    public void ApplyRemoteStatus(long userId, DateTime lastOnlineUtc, bool online)
    {
        var item = inMemoryRepository.Find(userId);
        if (item == null)
        {
            item = new UserStatus(userId, online);
            item.SetLastOnline(lastOnlineUtc);
            inMemoryRepository.Insert(userId, item);
        }
        else
        {
            item.ApplyRemote(lastOnlineUtc, online);
        }
    }

    public async Task LoadFromDatabaseAsync()
    {
        var statuses = await Collection.Find(Builders<UserStatusMongoModel>.Filter.Empty).ToListAsync();
        foreach (var s in statuses)
        {
            var userStatus = new UserStatus(s.UserId, false);
            inMemoryRepository.Insert(s.UserId, userStatus);
            userStatus.SetLastOnline(s.LastOnline);
        }
    }

    // Mirror of the client's presence logic (MessagesController.updateTimerProc):
    // the active account re-sends account.updateStatus(offline=false) roughly every
    // 55s while foreground, and background accounts stop pinging. OnlineWindowSeconds (90s)
    // covers the ~55s client refresh plus network margin.
    internal const int OnlineWindowSeconds = 90;

    internal static IUserStatus GetUserStatus(DateTime lastUpdateUtcTime, bool isOnline, DateTime? utcNow = null)
    {
        var now = utcNow ?? DateTime.UtcNow;
        var timespan = (now - lastUpdateUtcTime).TotalSeconds;
        const int day = 60 * 60 * 24;
        var expire = lastUpdateUtcTime.AddSeconds(OnlineWindowSeconds).ToTimestamp();

        if (isOnline && timespan < OnlineWindowSeconds)
        {
            return new TUserStatusOnline { Expires = expire };
        }

        // Inactive for more than 30 days degrades to userStatusEmpty ("last seen a long time ago").
        if (timespan >= 30 * day)
        {
            return new TUserStatusEmpty();
        }

        // Once the online ping window elapses without an explicit offline call, report exact
        // userStatusOffline; privacy-based coarsening happens in PrivacyMaskingHelper.
        var effectiveLastOnline = isOnline
            ? Math.Min(expire, now.ToTimestamp() - 1)
            : Math.Min(lastUpdateUtcTime.ToTimestamp(), now.ToTimestamp() - 1);

        return new TUserStatusOffline { WasOnline = effectiveLastOnline };
    }
}
