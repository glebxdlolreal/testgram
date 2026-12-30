using MyTelegram.Messenger.Services.WebFiles;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Upload;

/// <summary>
/// Returns the content of a web file — a signed proxied <c>webDocument</c>, a static map tile
/// (<c>inputWebFileGeoPointLocation</c>), or a music album cover (<c>inputWebFileAudioAlbumThumbLocation</c>).
/// See https://corefork.telegram.org/method/upload.getWebFile
/// </summary>
internal sealed class GetWebFileHandler(
    IWebDocumentUrlSigner urlSigner,
    IWebFileFetcher fetcher,
    ILogger<GetWebFileHandler> logger,
    IWebFileMediaResolver? mediaResolver = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Upload.RequestGetWebFile, MyTelegram.Schema.Upload.IWebFile>
{
    /// <summary>Clients read a file in slices; this is the largest one that will be answered.</summary>
    private const int MaxLimit = 1024 * 1024;

    protected override async Task<MyTelegram.Schema.Upload.IWebFile> HandleCoreAsync(IRequestInput input,
        MyTelegram.Schema.Upload.RequestGetWebFile obj)
    {
        if (obj.Offset < 0)
        {
            RpcErrors.RpcErrors400.OffsetInvalid.ThrowRpcError();
        }

        if (obj.Limit is <= 0 or > MaxLimit)
        {
            RpcErrors.RpcErrors400.LimitInvalid.ThrowRpcError();
        }

        WebFileBody? body = null;

        switch (obj.Location)
        {
            case TInputWebFileLocation location when !string.IsNullOrEmpty(location.Url):
                if (!urlSigner.IsSignatureValid(location.Url, location.AccessHash))
                {
                    logger.LogWarning("User {UserId} asked for a web file with a hash this server did not issue",
                        input.UserId);
                    RpcErrors.RpcErrors400.LocationInvalid.ThrowRpcError();
                }

                body = await fetcher.GetAsync(location.Url, null);
                break;

            case TInputWebFileGeoPointLocation geoLocation:
                if (mediaResolver == null)
                {
                    RpcErrors.RpcErrors400.LocationInvalid.ThrowRpcError();
                }

                body = await mediaResolver!.ResolveGeoPointAsync(geoLocation);
                break;

            case TInputWebFileAudioAlbumThumbLocation audioLocation:
                if (mediaResolver == null)
                {
                    RpcErrors.RpcErrors400.LocationInvalid.ThrowRpcError();
                }

                body = await mediaResolver!.ResolveAudioAlbumThumbAsync(audioLocation);
                break;

            default:
                RpcErrors.RpcErrors400.LocationInvalid.ThrowRpcError();
                break;
        }

        if (body == null)
        {
            RpcErrors.RpcErrors400.WebfileNotAvailable.ThrowRpcError();
        }

        var bytes = body!.Bytes;
        var offset = Math.Min(obj.Offset, bytes.Length);
        var length = Math.Min(obj.Limit, bytes.Length - offset);

        return new MyTelegram.Schema.Upload.TWebFile
        {
            // The full size, not the slice: clients use it to know how much is left to read.
            Size = bytes.Length,
            MimeType = body.MimeType,
            FileType = WebFileTypeMapper.Map(body.MimeType),
            Mtime = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Bytes = new ReadOnlyMemory<byte>(bytes, offset, length)
        };
    }
}

/// <summary>
/// Maps a mime type onto the <c>storage.FileType</c> a client is told to expect. Clients pick a decoder
/// from it, so a wrong answer here shows up as a preview that never renders.
/// </summary>
internal static class WebFileTypeMapper
{
    public static MyTelegram.Schema.Storage.IFileType Map(string? mimeType)
    {
        return mimeType?.ToLowerInvariant() switch
        {
            "video/mp4" => new MyTelegram.Schema.Storage.TFileMp4(),
            "image/gif" => new MyTelegram.Schema.Storage.TFileGif(),
            "image/png" => new MyTelegram.Schema.Storage.TFilePng(),
            "image/jpeg" or "image/jpg" => new MyTelegram.Schema.Storage.TFileJpeg(),
            "image/webp" => new MyTelegram.Schema.Storage.TFileWebp(),
            "video/quicktime" => new MyTelegram.Schema.Storage.TFileMov(),
            "audio/mpeg" or "audio/mp3" => new MyTelegram.Schema.Storage.TFileMp3(),
            "application/pdf" => new MyTelegram.Schema.Storage.TFilePdf(),
            _ => new MyTelegram.Schema.Storage.TFileUnknown()
        };
    }
}
