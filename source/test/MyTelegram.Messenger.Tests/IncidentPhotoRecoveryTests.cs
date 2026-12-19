using MyTelegram.Domain.Aggregates.Photo;

namespace MyTelegram.Messenger.Tests;

public sealed class IncidentPhotoRecoveryTests
{
    [Fact]
    public async Task Restores_only_original_deleted_profile_photo_once()
    {
        var original = new PhotoItem(71, 102, [1, 2, 3], 1700000000, 2, 1024, IsProfilePhoto: true);
        var aggregate = new PhotoAggregate(PhotoId.Create(71));
        aggregate.CreatePhoto(42, original);
        var handler = new RestoreProfilePhotoCommandHandler();
        var restore = new RestoreProfilePhotoCommand(42, 71);
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.ExecuteAsync(aggregate, restore, default));
        aggregate.DeletePhoto(42);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            handler.ExecuteAsync(aggregate, new RestoreProfilePhotoCommand(43, 71), default));
        await handler.ExecuteAsync(aggregate, restore, default);
        Assert.Equal(original, Assert.IsType<PhotoCreatedEvent>(aggregate.UncommittedEvents.Last().AggregateEvent).Photo);
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.ExecuteAsync(aggregate, restore, default));
    }
}
