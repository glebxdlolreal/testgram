namespace MyTelegram.Messenger.Services.Gifs;

public interface ISentGifProcessor
{
    Task PrepareAsync(IRequestInput input, IMessageMedia? media, CancellationToken cancellationToken = default);
}

public class SentGifProcessor(IGifTranscodeService transcodeService) : ISentGifProcessor, ITransientDependency
{
    public async Task PrepareAsync(IRequestInput input, IMessageMedia? media,
        CancellationToken cancellationToken = default)
    {
        if (media is not TMessageMediaDocument { Document: TDocument document } attachment ||
            !GifDocumentHelper.NeedsMp4Conversion(document))
        {
            return;
        }

        var converted = await transcodeService.EnsureMp4Async(input.UserId, document, cancellationToken);
        if (converted != null)
        {
            attachment.Document = converted;
        }
    }
}
