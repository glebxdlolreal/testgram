namespace MyTelegram.Messenger.Services.Interfaces;

public record SavePhotoResult(long PhotoId, IPhoto Photo, int Size = 0);