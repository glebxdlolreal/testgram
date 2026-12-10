using MyTelegram.Messenger.Services.Themes;
using MyTelegram.Messenger.Services.VideoProcessing;
using SixLabors.ImageSharp;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Upload theme
/// Possible errors
/// Code Type Description
/// 400 THEME_FILE_INVALID Invalid theme file provided.
/// 400 THEME_MIME_INVALID The theme's MIME type is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.uploadTheme"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class UploadThemeHandler(
    IMediaHelper mediaHelper,
    ICloudThemeService cloudThemeService,
    IFileReferenceHelper fileReferenceHelper,
    IStoredFileStorage storedFileStorage,
    ILogger<UploadThemeHandler> logger)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestUploadTheme, MyTelegram.Schema.IDocument>
{
    protected override async Task<MyTelegram.Schema.IDocument> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestUploadTheme obj)
    {
        var format = ThemeFormatHelper.ExtractFormatFromMimeOrThrow(obj.MimeType);
        var normalizedMimeType = $"{ThemeFormatHelper.MimePrefix}{format}";

        if (obj.File is not (MyTelegram.Schema.TInputFile or MyTelegram.Schema.TInputFileBig))
        {
            RpcErrors.RpcErrors400.ThemeFileInvalid.ThrowRpcError();
        }

        if (obj.Thumb != null &&
            obj.Thumb is not (MyTelegram.Schema.TInputFile or MyTelegram.Schema.TInputFileBig))
        {
            RpcErrors.RpcErrors400.ThemeFileInvalid.ThrowRpcError();
        }

        var fileName = ThemeFormatHelper.NormalizeFileNameOrThrow(obj.FileName, obj.File, format);

        MyTelegram.Schema.IMessageMedia? media;
        try
        {
            media = await mediaHelper.SaveMediaAsync(new MyTelegram.Schema.TInputMediaUploadedDocument
            {
                File = obj.File,
                Thumb = obj.Thumb,
                MimeType = normalizedMimeType,
                Attributes = new TVector<MyTelegram.Schema.IDocumentAttribute>
                {
                    new MyTelegram.Schema.TDocumentAttributeFilename
                    {
                        FileName = fileName
                    }
                }
            }, input.UserId);
        }
        catch (RpcException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "File server rejected uploaded theme {FileName} ({MimeType}) for UserId={UserId}",
                fileName, normalizedMimeType, input.UserId);
            RpcErrors.RpcErrors400.ThemeFileInvalid.ThrowRpcError();
            return null!;
        }

        if (media is not MyTelegram.Schema.TMessageMediaDocument { Document: MyTelegram.Schema.TDocument document } ||
            document.Id == 0)
        {
            logger.LogWarning("File server returned no document for theme {FileName} ({MimeType}) for UserId={UserId}",
                fileName, normalizedMimeType, input.UserId);
            RpcErrors.RpcErrors400.ThemeFileInvalid.ThrowRpcError();
            return null!;
        }

        document.MimeType = normalizedMimeType;
        document.FileReference = fileReferenceHelper.Create(AccessHashType.Document, document.Id);
        document.Thumbs ??= new TVector<MyTelegram.Schema.IPhotoSize>();
        document.VideoThumbs ??= new TVector<MyTelegram.Schema.IVideoSize>();
        document.Attributes ??= new TVector<MyTelegram.Schema.IDocumentAttribute>();
        if (!document.Attributes.OfType<MyTelegram.Schema.TDocumentAttributeFilename>().Any())
        {
            document.Attributes.Add(new MyTelegram.Schema.TDocumentAttributeFilename { FileName = fileName });
        }

        if (document.DcId <= 0)
        {
            document.DcId = MyTelegramConsts.MediaDcId;
        }

        // The closed file-server skips InputMediaUploadedDocument.Thumb for custom application/x-tgtheme-*
        // MIME types. Persist the uploaded JPEG preview under {documentId}_m in object storage so clients
        // receive a real downloadable thumbnail.
        if (obj.Thumb != null && document.Thumbs.Count == 0)
        {
            await TryPersistThemeThumbAsync(document, obj.Thumb, input.UserId);
        }

        await cloudThemeService.RecordUploadedDocumentAsync(input.UserId, document, format);

        logger.LogInformation(
            "Theme file uploaded: DocumentId={DocumentId}, Format={Format}, FileName={FileName}, Size={Size}, Thumbs={ThumbCount}, UserId={UserId}",
            document.Id, format, fileName, document.Size, document.Thumbs.Count, input.UserId);

        return document;
    }

    private async Task TryPersistThemeThumbAsync(MyTelegram.Schema.TDocument document, MyTelegram.Schema.IInputFile thumbFile, long userId)
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"theme-thumb-{document.Id}-{Guid.NewGuid():N}.jpg");
        try
        {
            var thumbMedia = await mediaHelper.SaveMediaAsync(new MyTelegram.Schema.TInputMediaUploadedDocument
            {
                File = thumbFile,
                MimeType = "image/jpeg",
                Attributes = new TVector<MyTelegram.Schema.IDocumentAttribute>
                {
                    new MyTelegram.Schema.TDocumentAttributeFilename { FileName = "theme-preview.jpg" }
                }
            }, userId);

            if (thumbMedia is not MyTelegram.Schema.TMessageMediaDocument { Document: MyTelegram.Schema.TDocument thumbDoc } ||
                thumbDoc.Id == 0)
            {
                return;
            }

            if (!await storedFileStorage.DownloadToFileAsync(thumbDoc.Id, tempPath))
            {
                return;
            }

            var info = await Image.IdentifyAsync(tempPath);
            if (info == null || info.Width <= 0 || info.Height <= 0)
            {
                return;
            }

            await storedFileStorage.UploadFileAsync(document.Id, tempPath, thumbSizeType: "m");

            var size = (int)new FileInfo(tempPath).Length;
            document.Thumbs.Add(new MyTelegram.Schema.TPhotoSize
            {
                Type = "m",
                W = info.Width,
                H = info.Height,
                Size = size
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to persist uploaded thumbnail for theme DocumentId={DocumentId}", document.Id);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Ignore temp cleanup failures.
            }
        }
    }
}
