using MyTelegram.Messenger.Services.Upload;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Upload;

/// <summary>
/// Download a CDN file.
/// See https://corefork.telegram.org/method/upload.getCdnFile
/// </summary>
internal sealed class GetCdnFileHandler(
    ICdnFileService cdnFileService)
    : RpcResultObjectHandler<MyTelegram.Schema.Upload.RequestGetCdnFile, MyTelegram.Schema.Upload.ICdnFile>
{
    protected override Task<MyTelegram.Schema.Upload.ICdnFile> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Upload.RequestGetCdnFile obj)
    {
        return cdnFileService.GetCdnFileAsync(obj.FileToken, obj.Offset, obj.Limit);
    }
}
