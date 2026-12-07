namespace MyTelegram.Messenger.Services.Interfaces;

public interface IMediaHelper
{
    MessageType GeMessageType(IMessageMedia? media);

    Task<IEncryptedFile> SaveEncryptedFileAsync(long reqMsgId,
        IInputEncryptedFile encryptedFile);

    Task<IMessageMedia?> SaveMediaAsync(IInputMedia? media);

    Task<IMessageMedia?> SaveMediaAsync(IInputMedia? media, long selfUserId);

    Task<SavePhotoResult> SavePhotoAsync(long reqMsgId,
        long userId,
        long fileId,
        bool hasVideo,
        double? videoStartTs,
        int parts,
        string? name,
        string? md5,
        IVideoSize? videoEmojiMarkup = null,
        bool isProfilePhoto = false,
        long? photoOwnerUserId = null
    );

    Task<SavePhotoResult> SavePhotoToFileServerAsync(long reqMsgId,
        long userId,
        long fileId,
        bool hasVideo,
        double? videoStartTs,
        int parts,
        string? name,
        string? md5,
        IVideoSize? videoEmojiMarkup = null,
        bool isProfilePhoto = false
    );

    Task CreatePhotoAsync(long userId, IPhoto photo, bool hasVideo, int size, bool isProfilePhoto);
}