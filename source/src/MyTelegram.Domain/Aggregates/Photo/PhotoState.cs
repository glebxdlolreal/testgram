namespace MyTelegram.Domain.Aggregates.Photo;

public class PhotoState : AggregateState<PhotoAggregate, PhotoId, PhotoState>,
    IApply<PhotoCreatedEvent>,
    IApply<PhotoDeletedEvent>,
    IApply<SetAsProfilePhotoCompletedEvent>
{
    public long UserId { get; private set; }
    public bool Deleted { get; private set; }
    public PhotoItem Photo { get; private set; } = null!;

    public void Apply(PhotoCreatedEvent aggregateEvent)
    {
        UserId = aggregateEvent.UserId;
        Deleted = false;
        Photo = aggregateEvent.Photo;
    }

    public void Apply(PhotoDeletedEvent aggregateEvent)
    {
        Deleted = true;
    }

    public void Apply(SetAsProfilePhotoCompletedEvent aggregateEvent)
    {
        
    }
}
