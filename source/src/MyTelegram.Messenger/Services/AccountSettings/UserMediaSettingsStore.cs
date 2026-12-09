using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.AccountSettings;

public sealed class AutoDownloadPresetDocument
{
    public bool Disabled { get; set; }
    public bool VideoPreloadLarge { get; set; }
    public bool AudioPreloadNext { get; set; }
    public bool PhonecallsLessData { get; set; }
    public bool StoriesPreload { get; set; }
    public int PhotoSizeMax { get; set; }
    public long VideoSizeMax { get; set; }
    public long FileSizeMax { get; set; }
    public int VideoUploadMaxbitrate { get; set; }
    public int SmallQueueActiveOperationsMax { get; set; }
    public int LargeQueueActiveOperationsMax { get; set; }

    public MyTelegram.Schema.TAutoDownloadSettings ToTl() => new()
    {
        Disabled = Disabled,
        VideoPreloadLarge = VideoPreloadLarge,
        AudioPreloadNext = AudioPreloadNext,
        PhonecallsLessData = PhonecallsLessData,
        StoriesPreload = StoriesPreload,
        PhotoSizeMax = PhotoSizeMax,
        VideoSizeMax = VideoSizeMax,
        FileSizeMax = FileSizeMax,
        VideoUploadMaxbitrate = VideoUploadMaxbitrate,
        SmallQueueActiveOperationsMax = SmallQueueActiveOperationsMax,
        LargeQueueActiveOperationsMax = LargeQueueActiveOperationsMax
    };

    public static AutoDownloadPresetDocument FromTl(MyTelegram.Schema.IAutoDownloadSettings s) => new()
    {
        Disabled = s.Disabled,
        VideoPreloadLarge = s.VideoPreloadLarge,
        AudioPreloadNext = s.AudioPreloadNext,
        PhonecallsLessData = s.PhonecallsLessData,
        StoriesPreload = s.StoriesPreload,
        PhotoSizeMax = s.PhotoSizeMax,
        VideoSizeMax = s.VideoSizeMax,
        FileSizeMax = s.FileSizeMax,
        VideoUploadMaxbitrate = s.VideoUploadMaxbitrate,
        SmallQueueActiveOperationsMax = s.SmallQueueActiveOperationsMax,
        LargeQueueActiveOperationsMax = s.LargeQueueActiveOperationsMax
    };
}

public sealed class UserAutoDownloadSettingsDocument
{
    [BsonId]
    public long Id { get; set; } // UserId

    public AutoDownloadPresetDocument Low { get; set; } = DefaultLow();
    public AutoDownloadPresetDocument Medium { get; set; } = DefaultMedium();
    public AutoDownloadPresetDocument High { get; set; } = DefaultHigh();
    public long UpdatedAt { get; set; }

    public static AutoDownloadPresetDocument DefaultLow() => new()
    {
        Disabled = false,
        VideoPreloadLarge = false,
        AudioPreloadNext = true,
        PhonecallsLessData = true,
        StoriesPreload = false,
        PhotoSizeMax = 1024 * 1024,
        VideoSizeMax = 1024 * 1024,
        FileSizeMax = 512 * 1024,
        VideoUploadMaxbitrate = 50,
        SmallQueueActiveOperationsMax = 2,
        LargeQueueActiveOperationsMax = 2
    };

    public static AutoDownloadPresetDocument DefaultMedium() => new()
    {
        Disabled = false,
        VideoPreloadLarge = true,
        AudioPreloadNext = true,
        PhonecallsLessData = false,
        StoriesPreload = true,
        PhotoSizeMax = 1024 * 1024,
        VideoSizeMax = 10 * 1024 * 1024,
        FileSizeMax = 1024 * 1024,
        VideoUploadMaxbitrate = 100,
        SmallQueueActiveOperationsMax = 4,
        LargeQueueActiveOperationsMax = 2
    };

    public static AutoDownloadPresetDocument DefaultHigh() => new()
    {
        Disabled = false,
        VideoPreloadLarge = true,
        AudioPreloadNext = true,
        PhonecallsLessData = false,
        StoriesPreload = true,
        PhotoSizeMax = 1024 * 1024,
        VideoSizeMax = 15 * 1024 * 1024,
        FileSizeMax = 3 * 1024 * 1024,
        VideoUploadMaxbitrate = 100,
        SmallQueueActiveOperationsMax = 4,
        LargeQueueActiveOperationsMax = 2
    };
}

public sealed class AutoSaveSettingEntry
{
    public bool Photos { get; set; }
    public bool Videos { get; set; }
    public long? VideoMaxSize { get; set; }

    public MyTelegram.Schema.TAutoSaveSettings ToTl() => new()
    {
        Photos = Photos,
        Videos = Videos,
        VideoMaxSize = VideoMaxSize
    };

    public static AutoSaveSettingEntry FromTl(MyTelegram.Schema.IAutoSaveSettings s) => new()
    {
        Photos = s.Photos,
        Videos = s.Videos,
        VideoMaxSize = s.VideoMaxSize
    };
}

public sealed class AutoSaveExceptionEntry
{
    public PeerType PeerType { get; set; }
    public long PeerId { get; set; }
    public AutoSaveSettingEntry Settings { get; set; } = new();
}

public sealed class UserAutoSaveSettingsDocument
{
    [BsonId]
    public long Id { get; set; } // UserId

    public AutoSaveSettingEntry UsersSettings { get; set; } = new();
    public AutoSaveSettingEntry ChatsSettings { get; set; } = new();
    public AutoSaveSettingEntry BroadcastsSettings { get; set; } = new();
    public List<AutoSaveExceptionEntry> Exceptions { get; set; } = [];
    public long UpdatedAt { get; set; }
}

public interface IUserMediaSettingsStore
{
    Task<UserAutoDownloadSettingsDocument> GetAutoDownloadSettingsAsync(long userId, CancellationToken cancellationToken = default);
    Task SaveAutoDownloadSettingsAsync(long userId, bool low, bool high, MyTelegram.Schema.IAutoDownloadSettings settings, CancellationToken cancellationToken = default);
    Task<UserAutoSaveSettingsDocument> GetAutoSaveSettingsAsync(long userId, CancellationToken cancellationToken = default);
    Task SaveAutoSaveSettingsAsync(long userId, bool users, bool chats, bool broadcasts, Peer? peer, MyTelegram.Schema.IAutoSaveSettings settings, CancellationToken cancellationToken = default);
    Task DeleteAutoSaveExceptionsAsync(long userId, CancellationToken cancellationToken = default);
}

public sealed class UserMediaSettingsStore(IMongoDatabase database) : IUserMediaSettingsStore, ISingletonDependency
{
    public const string AutoDownloadCollectionName = "user_auto_download_settings";
    public const string AutoSaveCollectionName = "user_auto_save_settings";

    private IMongoCollection<UserAutoDownloadSettingsDocument> AutoDownloadCollection =>
        database.GetCollection<UserAutoDownloadSettingsDocument>(AutoDownloadCollectionName);

    private IMongoCollection<UserAutoSaveSettingsDocument> AutoSaveCollection =>
        database.GetCollection<UserAutoSaveSettingsDocument>(AutoSaveCollectionName);

    public async Task<UserAutoDownloadSettingsDocument> GetAutoDownloadSettingsAsync(long userId, CancellationToken cancellationToken = default)
    {
        var doc = await AutoDownloadCollection.Find(p => p.Id == userId).FirstOrDefaultAsync(cancellationToken);
        return doc ?? new UserAutoDownloadSettingsDocument { Id = userId };
    }

    public async Task SaveAutoDownloadSettingsAsync(
        long userId,
        bool low,
        bool high,
        MyTelegram.Schema.IAutoDownloadSettings settings,
        CancellationToken cancellationToken = default)
    {
        var doc = await GetAutoDownloadSettingsAsync(userId, cancellationToken);
        var entry = AutoDownloadPresetDocument.FromTl(settings);

        if (low)
        {
            doc.Low = entry;
        }
        else if (high)
        {
            doc.High = entry;
        }
        else
        {
            doc.Medium = entry;
        }

        doc.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await AutoDownloadCollection.ReplaceOneAsync(
            p => p.Id == userId,
            doc,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    public async Task<UserAutoSaveSettingsDocument> GetAutoSaveSettingsAsync(long userId, CancellationToken cancellationToken = default)
    {
        var doc = await AutoSaveCollection.Find(p => p.Id == userId).FirstOrDefaultAsync(cancellationToken);
        return doc ?? new UserAutoSaveSettingsDocument { Id = userId };
    }

    public async Task SaveAutoSaveSettingsAsync(
        long userId,
        bool users,
        bool chats,
        bool broadcasts,
        Peer? peer,
        MyTelegram.Schema.IAutoSaveSettings settings,
        CancellationToken cancellationToken = default)
    {
        var doc = await GetAutoSaveSettingsAsync(userId, cancellationToken);
        var entry = AutoSaveSettingEntry.FromTl(settings);

        if (peer != null)
        {
            doc.Exceptions.RemoveAll(e => e.PeerType == peer.PeerType && e.PeerId == peer.PeerId);
            doc.Exceptions.Add(new AutoSaveExceptionEntry
            {
                PeerType = peer.PeerType,
                PeerId = peer.PeerId,
                Settings = entry
            });
        }
        else
        {
            if (users) doc.UsersSettings = entry;
            if (chats) doc.ChatsSettings = entry;
            if (broadcasts) doc.BroadcastsSettings = entry;
        }

        doc.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await AutoSaveCollection.ReplaceOneAsync(
            p => p.Id == userId,
            doc,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    public async Task DeleteAutoSaveExceptionsAsync(long userId, CancellationToken cancellationToken = default)
    {
        await AutoSaveCollection.UpdateOneAsync(
            p => p.Id == userId,
            Builders<UserAutoSaveSettingsDocument>.Update
                .Set(p => p.Exceptions, [])
                .Set(p => p.UpdatedAt, DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
            cancellationToken: cancellationToken);
    }
}
