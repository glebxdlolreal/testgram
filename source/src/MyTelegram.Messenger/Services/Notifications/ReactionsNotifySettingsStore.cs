using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Notifications;

public sealed class ReactionsNotifySettingsDocument
{
    [BsonId]
    public long Id { get; set; } // UserId

    public bool ShowPreviews { get; set; } = true;

    /// <summary>None, All, Contacts.</summary>
    public string? MessagesNotifyFrom { get; set; } = "All";

    /// <summary>None, All, Contacts.</summary>
    public string? StoriesNotifyFrom { get; set; } = "All";
    public string? PollVotesNotifyFrom { get; set; } = "All";

    public string SoundType { get; set; } = "Default";
    public string? SoundTitle { get; set; }
    public string? SoundData { get; set; }
    public long SoundRingtoneId { get; set; }
    public long UpdatedAt { get; set; }

    public TReactionsNotifySettings ToTl() => new()
    {
        ShowPreviews = ShowPreviews,
        MessagesNotifyFrom = ToNotifyFrom(MessagesNotifyFrom),
        StoriesNotifyFrom = ToNotifyFrom(StoriesNotifyFrom),
        PollVotesNotifyFrom = ToNotifyFrom(PollVotesNotifyFrom),
        Sound = ToSound()
    };

    private static IReactionNotificationsFrom? ToNotifyFrom(string? value) => value switch
    {
        "All" => new TReactionNotificationsFromAll(),
        "Contacts" => new TReactionNotificationsFromContacts(),
        _ => null
    };

    private INotificationSound ToSound() => SoundType switch
    {
        "None" => new TNotificationSoundNone(),
        "Local" => new TNotificationSoundLocal { Title = SoundTitle ?? string.Empty, Data = SoundData ?? string.Empty },
        "Ringtone" => new TNotificationSoundRingtone { Id = SoundRingtoneId },
        _ => new TNotificationSoundDefault()
    };

    public static ReactionsNotifySettingsDocument FromTl(long userId, TReactionsNotifySettings s)
    {
        var doc = new ReactionsNotifySettingsDocument
        {
            Id = userId,
            ShowPreviews = s.ShowPreviews,
            MessagesNotifyFrom = FromNotifyFrom(s.MessagesNotifyFrom),
            StoriesNotifyFrom = FromNotifyFrom(s.StoriesNotifyFrom),
            PollVotesNotifyFrom = FromNotifyFrom(s.PollVotesNotifyFrom),
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };

        switch (s.Sound)
        {
            case TNotificationSoundNone:
                doc.SoundType = "None";
                break;
            case TNotificationSoundLocal local:
                doc.SoundType = "Local";
                doc.SoundTitle = local.Title;
                doc.SoundData = local.Data;
                break;
            case TNotificationSoundRingtone ringtone:
                doc.SoundType = "Ringtone";
                doc.SoundRingtoneId = ringtone.Id;
                break;
            default:
                doc.SoundType = "Default";
                break;
        }

        return doc;
    }

    private static string? FromNotifyFrom(IReactionNotificationsFrom? from) => from switch
    {
        TReactionNotificationsFromAll => "All",
        TReactionNotificationsFromContacts => "Contacts",
        _ => null
    };
}

/// <summary>
/// Dedicated store (<c>user_reactions_notify_settings</c>) for reaction notification preferences,
/// avoiding raw writes to <c>eventflow-userreadmodel</c> and exposing settings to the push pipeline.
/// </summary>
public interface IReactionsNotifySettingsStore
{
    Task<ReactionsNotifySettingsDocument> GetAsync(long userId, CancellationToken cancellationToken = default);
    Task<ReactionsNotifySettingsDocument> SaveAsync(long userId, TReactionsNotifySettings settings, CancellationToken cancellationToken = default);
}

public sealed class ReactionsNotifySettingsStore(IMongoDatabase database)
    : IReactionsNotifySettingsStore, ISingletonDependency
{
    public const string CollectionName = "user_reactions_notify_settings";

    private IMongoCollection<ReactionsNotifySettingsDocument> Collection =>
        database.GetCollection<ReactionsNotifySettingsDocument>(CollectionName);

    public async Task<ReactionsNotifySettingsDocument> GetAsync(long userId, CancellationToken cancellationToken = default)
    {
        var doc = await Collection.Find(p => p.Id == userId).FirstOrDefaultAsync(cancellationToken);
        return doc ?? new ReactionsNotifySettingsDocument { Id = userId };
    }

    public async Task<ReactionsNotifySettingsDocument> SaveAsync(
        long userId,
        TReactionsNotifySettings settings,
        CancellationToken cancellationToken = default)
    {
        var doc = ReactionsNotifySettingsDocument.FromTl(userId, settings);
        await Collection.ReplaceOneAsync(
            p => p.Id == userId,
            doc,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
        return doc;
    }
}
