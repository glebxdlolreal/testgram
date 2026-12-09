using MongoDB.Driver;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Services.Stories;

/// <summary>
/// Archives newly expired stories and emits expiration <c>updateStory</c> pushes to eligible viewers.
/// </summary>
public interface IStoryArchiveProcessor
{
    Task<int> ArchiveExpiredStoriesAsync(CancellationToken cancellationToken = default);
}

public sealed class StoryArchiveProcessor(
    IMongoDatabase mongoDatabase,
    ILogger<StoryArchiveProcessor> logger,
    IStoryUpdatesSender? storyUpdatesSender = null)
    : IStoryArchiveProcessor, ITransientDependency
{
    private readonly IMongoCollection<StoryDocument> _storyCollection =
        mongoDatabase.GetCollection<StoryDocument>("stories");

    public async Task<int> ArchiveExpiredStoriesAsync(CancellationToken cancellationToken = default)
    {
        var currentTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var f = Builders<StoryDocument>.Filter;

        // Find stories that have expired, are not deleted, and have not yet been archived/notified.
        var filter = f.And(
            f.Lte(s => s.ExpireDate, currentTime),
            f.Eq(s => s.Deleted, false),
            f.Or(
                f.Ne(s => s.ExpiredNotified, true),
                f.Eq(s => s.Archived, false)));

        var expiredStories = await _storyCollection.Find(filter).ToListAsync(cancellationToken);
        if (expiredStories.Count == 0)
        {
            return 0;
        }

        var processedCount = 0;
        var nowUnix = (int)currentTime;

        foreach (var story in expiredStories)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Atomically claim this expired story so concurrent sweeps never emit duplicate pushes.
            var claimFilter = f.And(
                f.Eq(s => s.Id, story.Id),
                f.Or(
                    f.Ne(s => s.ExpiredNotified, true),
                    f.Eq(s => s.Archived, false)));

            var update = Builders<StoryDocument>.Update
                .Set(s => s.Archived, true)
                .Set(s => s.ExpiredNotified, true);

            var claimResult = await _storyCollection.UpdateOneAsync(claimFilter, update, cancellationToken: cancellationToken);
            if (claimResult.ModifiedCount == 0)
            {
                continue;
            }

            processedCount++;

            if (storyUpdatesSender != null && !story.Pinned)
            {
                try
                {
                    var expirationUpdate = new TUpdates
                    {
                        Updates = new TVector<IUpdate>
                        {
                            new TUpdateStory
                            {
                                Peer = StoryHelper.CreatePeer(story.OwnerPeerType, story.OwnerPeerId),
                                Story = new TStoryItemDeleted { Id = story.StoryId }
                            }
                        },
                        Chats = new TVector<IChat>(),
                        Users = new TVector<IUser>(),
                        Date = nowUnix
                    };

                    await storyUpdatesSender.PushStoryUpdateAsync(story, expirationUpdate);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to push expiration update for story {PeerId}:{StoryId}",
                        story.OwnerPeerId, story.StoryId);
                }
            }
        }

        if (processedCount > 0)
        {
            logger.LogInformation("Archived and notified {Count} expired stories", processedCount);
        }

        return processedCount;
    }
}
