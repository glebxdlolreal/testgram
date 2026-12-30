using MyTelegram.Messenger.Services.Upload;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Upload;

/// <summary>
/// Request a reupload of a certain file to a CDN DC.
/// See https://corefork.telegram.org/method/upload.reuploadCdnFile
/// </summary>
internal sealed class ReuploadCdnFileHandler(
    ICdnFileService cdnFileService)
    : RpcResultObjectHandler<MyTelegram.Schema.Upload.RequestReuploadCdnFile, TVector<MyTelegram.Schema.IFileHash>>
{
    protected override Task<TVector<MyTelegram.Schema.IFileHash>> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Upload.RequestReuploadCdnFile obj)
    {
        return cdnFileService.ReuploadCdnFileAsync(obj.FileToken, obj.RequestToken);
    }
}
