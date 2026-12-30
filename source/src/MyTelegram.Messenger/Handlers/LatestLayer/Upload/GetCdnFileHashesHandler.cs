using MyTelegram.Messenger.Services.Upload;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Upload;

/// <summary>
/// Get SHA256 hashes for verifying downloaded CDN files.
/// See https://corefork.telegram.org/method/upload.getCdnFileHashes
/// </summary>
internal sealed class GetCdnFileHashesHandler(
    ICdnFileService cdnFileService)
    : RpcResultObjectHandler<MyTelegram.Schema.Upload.RequestGetCdnFileHashes, TVector<MyTelegram.Schema.IFileHash>>
{
    protected override Task<TVector<MyTelegram.Schema.IFileHash>> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Upload.RequestGetCdnFileHashes obj)
    {
        return cdnFileService.GetCdnFileHashesAsync(obj.FileToken, obj.Offset);
    }
}
