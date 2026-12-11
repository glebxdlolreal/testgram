namespace MyTelegram.Messenger.Services.VideoProcessing;

internal static class UploadedVideo
{
    public static async Task<TDocument> AssembleAsync(IMediaHelper mediaHelper, IInputFile video, string fileName, long userId)
    {
        var safeName = string.IsNullOrWhiteSpace(fileName) ? "video.mp4" : fileName;
        var media = await mediaHelper.SaveMediaAsync(new TInputMediaUploadedDocument
        {
            File = video,
            MimeType = "video/mp4",
            Attributes = [new TDocumentAttributeFilename { FileName = safeName }]
        }, userId);

        if (media is TMessageMediaDocument { Document: TDocument doc } && doc.Id != 0)
        {
            return doc;
        }

        RpcErrors.RpcErrors400.VideoFileInvalid.ThrowRpcError();
        return null!;
    }
}
