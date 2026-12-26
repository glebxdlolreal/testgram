using MyTelegram.Messenger.Services.Stickers;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Stickers;

/// <summary>
/// Set stickerset thumbnail
/// Possible errors
/// Code Type Description
/// 400 STICKERSET_INVALID The provided sticker set is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/stickers.setStickerSetThumb"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class SetStickerSetThumbHandler(
    IOwnedStickerSetResolver ownedStickerSetResolver,
    IStickerSetEditor stickerSetEditor,
    IStickerSetMapper stickerSetMapper)
    : RpcResultObjectHandler<MyTelegram.Schema.Stickers.RequestSetStickerSetThumb,
        MyTelegram.Schema.Messages.IStickerSet>
{
    protected override async Task<MyTelegram.Schema.Messages.IStickerSet> HandleCoreAsync(IRequestInput input,
        MyTelegram.Schema.Stickers.RequestSetStickerSetThumb obj)
    {
        var setDocument = await ownedStickerSetResolver.ResolveAsync(input, obj.Stickerset);

        var emojis = setDocument.GetBool("Emojis");
        if ((emojis && obj.Thumb != null) || (!emojis && obj.ThumbDocumentId.HasValue) ||
            (obj.ThumbDocumentId is long id && id != 0 && !setDocument.GetInt64List("DocumentIds").Contains(id)))
        {
            RpcErrors.RpcErrors400.StickersetInvalid.ThrowRpcError();
        }

        var thumbDocumentId = obj.Thumb is TInputDocument inputDocument
            ? inputDocument.Id
            : obj.ThumbDocumentId;

        await stickerSetEditor.SetThumbAsync(setDocument, thumbDocumentId);

        return await stickerSetMapper.BuildFullAsync(input, setDocument);
    }
}
