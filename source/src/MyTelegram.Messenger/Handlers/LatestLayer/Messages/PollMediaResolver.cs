namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

internal static class PollMediaResolver
{
    public static async Task<IMessageMedia?> ResolveAsync(IRequestInput input, IInputMedia? media,
        IMediaHelper helper, IAccessHashHelper2 hashes)
    {
        if (media == null) return null;
        if (media is not (TInputMediaPhoto { Id: TInputPhoto, TtlSeconds: null } or
            TInputMediaDocument { Id: TInputDocument, TtlSeconds: null } or
            TInputMediaUploadedPhoto { TtlSeconds: null } or TInputMediaUploadedDocument { TtlSeconds: null }))
            RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();

        var result = await helper.SaveMediaAsync(media, input.UserId);
        // Like rich messages, a file may carry either its stored hash or a session-specific one.
        switch (media, result)
        {
            case (TInputMediaPhoto { Id: TInputPhoto photo }, TMessageMediaPhoto { Photo: TPhoto stored })
                when stored.Id == photo.Id && photo.AccessHash != 0:
                if (photo.AccessHash != stored.AccessHash)
                    await hashes.CheckAccessHashAsync(input, photo.Id, photo.AccessHash, AccessHashType.Photo);
                break;
            case (TInputMediaDocument { Id: TInputDocument document }, TMessageMediaDocument { Document: TDocument stored })
                when stored.Id == document.Id && document.AccessHash != 0:
                if (document.AccessHash != stored.AccessHash)
                    await hashes.CheckAccessHashAsync(input, document.Id, document.AccessHash, AccessHashType.Document);
                break;
            case (TInputMediaUploadedPhoto, TMessageMediaPhoto { Photo: TPhoto }):
            case (TInputMediaUploadedDocument, TMessageMediaDocument { Document: TDocument }):
                break;
            default:
                RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();
                break;
        }

        return result;
    }
}
