namespace MyTelegram.Messenger.Services.Takeout;

/// <summary>
/// Forwards unwrapped <c>upload.getFile</c> requests that arrived inside <c>invokeWithTakeout</c>
/// on the messenger query lane to the external file-server so stored media (documents, photos,
/// thumbnails, profile pictures, stories, profile music, custom emojis) are served identically to
/// direct downloads.
/// </summary>
public interface ITakeoutFileForwarder
{
    Task ForwardAsync(IRequestInput input, MyTelegram.Schema.Upload.RequestGetFile request);
}
