using EventFlow.Commands;

namespace MyTelegram.Domain.Aggregates.Photo;

public sealed class RestoreProfilePhotoCommand(long owner, long photoId)
    : Command<PhotoAggregate, PhotoId, IExecutionResult>(PhotoId.Create(photoId))
{
    internal void Apply(PhotoAggregate aggregate) => aggregate.RestoreDeletedProfilePhoto(owner, photoId);
}

public sealed class RestoreProfilePhotoCommandHandler
    : CommandHandler<PhotoAggregate, PhotoId, RestoreProfilePhotoCommand>
{
    public override Task ExecuteAsync(PhotoAggregate aggregate, RestoreProfilePhotoCommand command,
        CancellationToken cancellationToken)
    {
        command.Apply(aggregate);
        return Task.CompletedTask;
    }
}
