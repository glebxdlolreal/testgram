namespace MyTelegram.Domain.Aggregates.Photo;

[EnableAutoGeneration]
public class PhotoAggregate : AggregateRoot<PhotoAggregate, PhotoId>
{
    private readonly PhotoState _state = new();

    public PhotoAggregate(PhotoId id) : base(id)
    {
        Register(_state);
    }

    public void SetAsProfilePhoto()
    {
        //Specs.AggregateIsCreated.ThrowFirstDomainErrorIfNotSatisfied(this);
        Emit(new SetAsProfilePhotoCompletedEvent(_state.Photo.Id));
    }

    public void CreatePhoto(long userId, PhotoItem photo)
    {
        Specs.AggregateIsNew.ThrowFirstDomainErrorIfNotSatisfied(this);
        Emit(new PhotoCreatedEvent(userId, photo));
    }

    internal void RestoreDeletedProfilePhoto(long owner, long photoId)
    {
        if (Version != 2 || !_state.Deleted || _state.UserId != owner || !_state.Photo.IsProfilePhoto ||
            _state.Photo.Id != photoId || Id.Value != PhotoId.Create(photoId).Value)
            throw new InvalidOperationException("The reviewed profile photo has changed");
        Emit(new PhotoCreatedEvent(owner, _state.Photo));
    }

    public void DeletePhoto(long userId/*,long accessHash*/)
    {
        Specs.AggregateIsCreated.ThrowFirstDomainErrorIfNotSatisfied(this);
        if (userId != _state.UserId)
        {
            RpcErrors.RpcErrors400.PhotoIdInvalid.ThrowRpcError();
        }

        //if (accessHash != _state.Photo.AccessHash)
        //{
        //    RpcErrors.RpcErrors400.PhotoInvalid.ThrowRpcError();
        //}

        Emit(new PhotoDeletedEvent(_state.UserId, _state.Photo));
    }
}
