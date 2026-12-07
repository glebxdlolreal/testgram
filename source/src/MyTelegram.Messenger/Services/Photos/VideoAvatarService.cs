using MyTelegram.Messenger.Services.VideoProcessing;

namespace MyTelegram.Messenger.Services.Photos;

public sealed record SaveProfilePhotoInput(
    long ReqMsgId,
    long UploaderUserId,
    long PhotoOwnerUserId,
    IInputFile? File,
    IInputFile? Video,
    double? VideoStartTs,
    IVideoSize? VideoEmojiMarkup,
    bool IsProfilePhoto);

/// <summary>
/// Orchestrates saving static and animated video profile/contact/channel avatars, including the
/// dual <c>file</c> + <c>video</c> payload sent by tdesktop and Android and the <c>video</c>-only
/// payload sent by iOS/Telethon/bots.
/// </summary>
public interface IVideoAvatarService
{
    Task<SavePhotoResult> SaveProfilePhotoAsync(SaveProfilePhotoInput input, CancellationToken cancellationToken = default);
}

public sealed class VideoAvatarService(
    IMediaHelper mediaHelper,
    IStoredFileStorage storedFileStorage,
    IVideoTranscoder videoTranscoder,
    IFfmpegLocator ffmpegLocator,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options,
    ILogger<VideoAvatarService> logger)
    : IVideoAvatarService, ITransientDependency
{
    private const string ProfileVideoSizeType = "u";
    private const string StrippedThumbType = "i";

    private VideoProcessingConfig Config => options.CurrentValue.VideoProcessing;

    public async Task<SavePhotoResult> SaveProfilePhotoAsync(SaveProfilePhotoInput input,
        CancellationToken cancellationToken = default)
    {
        if (input.File == null && input.Video == null && input.VideoEmojiMarkup == null)
        {
            RpcErrors.RpcErrors400.PhotoFileMissing.ThrowRpcError();
        }

        // Static photo or emoji/sticker markup without video: keep the existing fast path untouched.
        if (input.Video == null)
        {
            var staticFile = input.File != null ? ExtractInputFile(input.File) : default;
            if (input.File != null && staticFile.Parts <= 0)
            {
                RpcErrors.RpcErrors400.FilePartsInvalid.ThrowRpcError();
            }

            return await mediaHelper.SavePhotoAsync(
                input.ReqMsgId,
                input.UploaderUserId,
                staticFile.FileId,
                hasVideo: false,
                videoStartTs: input.VideoStartTs,
                parts: staticFile.Parts,
                name: staticFile.Name,
                md5: staticFile.Md5,
                videoEmojiMarkup: input.VideoEmojiMarkup,
                isProfilePhoto: input.IsProfilePhoto,
                photoOwnerUserId: input.PhotoOwnerUserId);
        }

        var videoFile = ExtractInputFile(input.Video);
        if (videoFile.Parts <= 0)
        {
            RpcErrors.RpcErrors400.FilePartsInvalid.ThrowRpcError();
        }

        if (input.File != null)
        {
            var coverFile = ExtractInputFile(input.File);
            if (coverFile.Parts <= 0)
            {
                RpcErrors.RpcErrors400.FilePartsInvalid.ThrowRpcError();
            }

            return await SaveDualFileAndVideoAvatarAsync(input, coverFile, videoFile, cancellationToken);
        }

        return await SaveVideoOnlyAvatarAsync(input, videoFile, cancellationToken);
    }

    /// <summary>
    /// Handles tdesktop / Android uploads where both a cropped static cover (<c>file</c>) and an
    /// animated MP4 loop (<c>video</c>) are provided.
    /// </summary>
    private async Task<SavePhotoResult> SaveDualFileAndVideoAvatarAsync(
        SaveProfilePhotoInput input,
        InputFileParts coverFile,
        InputFileParts videoFile,
        CancellationToken cancellationToken)
    {
        var workDir = CreateWorkDir();
        long tempVideoDocId = 0;
        try
        {
            // 1. Assemble and validate the video FIRST so invalid/too-long videos fail cleanly
            // before any photo metadata or cover photo is persisted.
            tempVideoDocId = await AssembleVideoViaSaveMediaAsync(input.Video!, videoFile.Name, input.UploaderUserId);
            var rawVideoPath = Path.Combine(workDir, "raw_video.mp4");
            if (!await storedFileStorage.DownloadToFileAsync(tempVideoDocId, rawVideoPath, cancellationToken) ||
                !File.Exists(rawVideoPath) || new FileInfo(rawVideoPath).Length == 0)
            {
                RpcErrors.RpcErrors400.VideoFileInvalid.ThrowRpcError();
            }

            var processedVideo = await ValidateAndNormalizeVideoAsync(rawVideoPath, workDir, input.VideoStartTs,
                cancellationToken);

            // 2. Save the user-chosen static cover via file-server (with isProfilePhoto=true so it
            // generates a/b/c sizes and the AES-CTR key/iv row in eventflow-filereadmodel).
            var coverResult = await mediaHelper.SavePhotoToFileServerAsync(
                input.ReqMsgId,
                input.UploaderUserId,
                coverFile.FileId,
                hasVideo: false,
                videoStartTs: null,
                parts: coverFile.Parts,
                name: coverFile.Name,
                md5: coverFile.Md5,
                videoEmojiMarkup: null,
                isProfilePhoto: true);

            if (coverResult.Photo is not TPhoto photo || photo.Id == 0)
            {
                RpcErrors.RpcErrors400.ImageProcessFailed.ThrowRpcError();
                return null!;
            }

            // 3. Encrypt the normalized MP4 with photo.Id's AES-CTR key/iv and store as {photoId}_u.
            await storedFileStorage.UploadEncryptedFileAsync(photo.Id, processedVideo.VideoPath, cancellationToken,
                ProfileVideoSizeType);

            // 4. Ensure standard profile sizes (a, b, c) and stripped thumb (i) are present.
            await EnsureCoverSizesAndStrippedThumbAsync(photo, workDir, cancellationToken);

            photo.VideoSizes =
            [
                new TVideoSize
                {
                    Type = ProfileVideoSizeType,
                    W = processedVideo.Width,
                    H = processedVideo.Height,
                    Size = processedVideo.FileSize,
                    VideoStartTs = processedVideo.VideoStartTs
                }
            ];

            await mediaHelper.CreatePhotoAsync(input.PhotoOwnerUserId, photo, hasVideo: true, processedVideo.FileSize,
                input.IsProfilePhoto);

            logger.LogInformation(
                "Saved dual file+video avatar {PhotoId} for owner {OwnerId} ({Width}x{Height}, {Size} bytes, startTs={StartTs})",
                photo.Id, input.PhotoOwnerUserId, processedVideo.Width, processedVideo.Height,
                processedVideo.FileSize, processedVideo.VideoStartTs);

            return new SavePhotoResult(photo.Id, photo);
        }
        finally
        {
            if (tempVideoDocId != 0)
            {
                await storedFileStorage.DeleteObjectAsync(tempVideoDocId, cancellationToken: CancellationToken.None);
            }

            CleanupWorkDir(workDir);
        }
    }

    /// <summary>
    /// Handles video-only uploads (iOS, Telethon, bots) where only <c>video</c> (and optional
    /// <c>video_start_ts</c>) is provided.
    /// </summary>
    private async Task<SavePhotoResult> SaveVideoOnlyAvatarAsync(
        SaveProfilePhotoInput input,
        InputFileParts videoFile,
        CancellationToken cancellationToken)
    {
        var workDir = CreateWorkDir();
        long allocatedPhotoId = 0;
        var persisted = false;
        try
        {
            TPhoto? photo = null;
            if (!ffmpegLocator.IsAvailable && !videoFile.IsBig)
            {
                // Without local ffmpeg, let file-server's SavePhoto attempt frame extraction.
                try
                {
                    var fileServerResult = await mediaHelper.SavePhotoToFileServerAsync(
                        input.ReqMsgId,
                        input.UploaderUserId,
                        videoFile.FileId,
                        hasVideo: true,
                        videoStartTs: input.VideoStartTs,
                        parts: videoFile.Parts,
                        name: videoFile.Name,
                        md5: videoFile.Md5,
                        videoEmojiMarkup: null,
                        isProfilePhoto: true);
                    photo = fileServerResult.Photo as TPhoto;
                }
                catch (Exception ex) when (ex is not RpcException and not OperationCanceledException)
                {
                    logger.LogWarning(ex,
                        "file-server SavePhoto(hasVideo=true) failed for file {FileId}; falling back to SaveMedia assembly",
                        videoFile.FileId);
                }
            }

            if (photo == null || photo.Id == 0)
            {
                // Assemble via SaveMedia directly when ffmpeg is available locally (or for TInputFileBig).
                // file-server writes the exact same (FileId, AccessHash, Date, Key, Iv) FileReadModel row,
                // avoids running redundant ffmpeg inside file-server, and does not crash file-server on
                // corrupt or non-standard video inputs before our validation runs.
                var doc = await AssembleVideoDocumentViaSaveMediaAsync(input.Video!, videoFile.Name, input.UploaderUserId);
                photo = new TPhoto
                {
                    Id = doc.Id,
                    AccessHash = doc.AccessHash,
                    FileReference = doc.FileReference.ToArray(),
                    Date = doc.Date,
                    DcId = doc.DcId,
                    Sizes = [],
                    VideoSizes = []
                };
            }

            allocatedPhotoId = photo.Id;
            var rawVideoPath = Path.Combine(workDir, "raw_video.mp4");
            if (!await storedFileStorage.DownloadToFileAsync(photo.Id, rawVideoPath, cancellationToken) ||
                !File.Exists(rawVideoPath) || new FileInfo(rawVideoPath).Length == 0)
            {
                RpcErrors.RpcErrors400.VideoFileInvalid.ThrowRpcError();
            }

            var processedVideo = await ValidateAndNormalizeVideoAsync(rawVideoPath, workDir, input.VideoStartTs,
                cancellationToken);

            // Upload normalized video to {photoId}_u encrypted with photoId's key/iv.
            await storedFileStorage.UploadEncryptedFileAsync(photo.Id, processedVideo.VideoPath, cancellationToken,
                ProfileVideoSizeType);

            // Extract static cover frame at video_start_ts (or frame 0) and build a/b/c + stripped i.
            if (ffmpegLocator.IsAvailable)
            {
                var framePath = Path.Combine(workDir, "cover_frame.jpg");
                var extracted = await videoTranscoder.ExtractFrameAtAsync(
                    processedVideo.VideoPath,
                    framePath,
                    processedVideo.VideoStartTs ?? 0,
                    640,
                    cancellationToken);
                if (!extracted)
                {
                    RpcErrors.RpcErrors400.ImageProcessFailed.ThrowRpcError();
                }

                // Store the static cover frame at base {photoId} so legacy / fallback base-key reads
                // receive a valid JPEG matching the dual file+video storage layout.
                await storedFileStorage.UploadEncryptedFileAsync(photo.Id, framePath, cancellationToken);

                var generated = ProfileAvatarImageHelper.GenerateThumbnails(framePath, workDir);
                var sizes = new TVector<IPhotoSize>();
                if (generated.StrippedThumbBytes is { Length: > 3 })
                {
                    sizes.Add(new TPhotoStrippedSize
                    {
                        Type = StrippedThumbType,
                        Bytes = generated.StrippedThumbBytes
                    });
                }

                foreach (var thumb in generated.Sizes)
                {
                    await storedFileStorage.UploadEncryptedFileAsync(photo.Id, thumb.FilePath, cancellationToken,
                        thumb.Type);
                    sizes.Add(new TPhotoSize
                    {
                        Type = thumb.Type,
                        W = thumb.Width,
                        H = thumb.Height,
                        Size = thumb.FileSize
                    });
                }

                photo.Sizes = sizes;
            }
            else
            {
                await storedFileStorage.UploadEncryptedFileAsync(photo.Id, processedVideo.VideoPath, cancellationToken);
                await EnsureCoverSizesAndStrippedThumbAsync(photo, workDir, cancellationToken);
            }

            photo.VideoSizes =
            [
                new TVideoSize
                {
                    Type = ProfileVideoSizeType,
                    W = processedVideo.Width,
                    H = processedVideo.Height,
                    Size = processedVideo.FileSize,
                    VideoStartTs = processedVideo.VideoStartTs
                }
            ];

            await mediaHelper.CreatePhotoAsync(input.PhotoOwnerUserId, photo, hasVideo: true, processedVideo.FileSize,
                input.IsProfilePhoto);
            persisted = true;

            logger.LogInformation(
                "Saved video-only avatar {PhotoId} for owner {OwnerId} ({Width}x{Height}, {Size} bytes, startTs={StartTs})",
                photo.Id, input.PhotoOwnerUserId, processedVideo.Width, processedVideo.Height,
                processedVideo.FileSize, processedVideo.VideoStartTs);

            return new SavePhotoResult(photo.Id, photo);
        }
        finally
        {
            if (!persisted && allocatedPhotoId != 0)
            {
                await CleanupFailedPhotoObjectsAsync(allocatedPhotoId);
            }

            CleanupWorkDir(workDir);
        }
    }

    private async Task<ProcessedProfileVideo> ValidateAndNormalizeVideoAsync(
        string rawVideoPath,
        string workDir,
        double? requestedStartTs,
        CancellationToken cancellationToken)
    {
        var rawLength = new FileInfo(rawVideoPath).Length;
        if (rawLength <= 0 || rawLength > Config.MaxAvatarVideoFileSizeBytes)
        {
            RpcErrors.RpcErrors400.VideoFileInvalid.ThrowRpcError();
        }

        if (!ffmpegLocator.IsAvailable)
        {
            if (!HasMp4Signature(rawVideoPath))
            {
                RpcErrors.RpcErrors400.VideoFileInvalid.ThrowRpcError();
            }

            logger.LogWarning("ffmpeg/ffprobe unavailable; accepting raw MP4 avatar without transcoding or duration check");
            var fallbackStartTs = requestedStartTs is > 0 && double.IsFinite(requestedStartTs.Value)
                ? requestedStartTs
                : null;
            return new ProcessedProfileVideo(rawVideoPath, Config.MaxAvatarDimension, Config.MaxAvatarDimension,
                (int)rawLength, fallbackStartTs);
        }

        var probed = await videoTranscoder.ProbeAsync(rawVideoPath, cancellationToken);
        if (probed == null || probed.Width <= 0 || probed.Height <= 0)
        {
            RpcErrors.RpcErrors400.VideoFileInvalid.ThrowRpcError();
        }

        var duration = probed!.ExactDurationSeconds > 0 ? probed.ExactDurationSeconds : probed.DurationSeconds;
        if (duration > Config.MaxAvatarDurationSeconds)
        {
            logger.LogWarning("Rejected profile video avatar: duration {Duration:F2}s exceeds max {MaxDuration:F2}s",
                duration, Config.MaxAvatarDurationSeconds);
            RpcErrors.RpcErrors400.VideoFileInvalid.ThrowRpcError();
        }

        var canRemux = string.Equals(probed.VideoCodec, "h264", StringComparison.OrdinalIgnoreCase) &&
                       (string.IsNullOrEmpty(probed.PixelFormat) ||
                        string.Equals(probed.PixelFormat, "yuv420p", StringComparison.OrdinalIgnoreCase)) &&
                       probed.Width <= Config.MaxAvatarDimension &&
                       probed.Height <= Config.MaxAvatarDimension &&
                       probed.Width % 2 == 0 &&
                       probed.Height % 2 == 0 &&
                       rawLength <= Config.RemuxMaxFileSizeBytes;

        var normalizedPath = Path.Combine(workDir, "normalized_avatar.mp4");
        var normalized = await videoTranscoder.NormalizeProfileVideoAsync(
            rawVideoPath, normalizedPath, Config.MaxAvatarDimension, remuxOnly: canRemux, cancellationToken);
        if (!normalized && canRemux)
        {
            normalized = await videoTranscoder.NormalizeProfileVideoAsync(
                rawVideoPath, normalizedPath, Config.MaxAvatarDimension, remuxOnly: false, cancellationToken);
        }

        if (!normalized || !File.Exists(normalizedPath) || new FileInfo(normalizedPath).Length == 0)
        {
            RpcErrors.RpcErrors400.VideoFileInvalid.ThrowRpcError();
        }

        var finalProbe = await videoTranscoder.ProbeAsync(normalizedPath, cancellationToken) ?? probed;
        var finalDuration = finalProbe.ExactDurationSeconds > 0 ? finalProbe.ExactDurationSeconds : duration;
        var finalSize = (int)new FileInfo(normalizedPath).Length;
        double? normalizedStartTs = null;
        if (requestedStartTs is > 0 && double.IsFinite(requestedStartTs.Value))
        {
            normalizedStartTs = finalDuration > 0.1
                ? Math.Min(requestedStartTs.Value, Math.Max(0, finalDuration - 0.05))
                : requestedStartTs.Value;
        }

        return new ProcessedProfileVideo(normalizedPath, finalProbe.Width, finalProbe.Height, finalSize,
            normalizedStartTs);
    }

    private async Task EnsureCoverSizesAndStrippedThumbAsync(TPhoto photo, string workDir,
        CancellationToken cancellationToken)
    {
        photo.Sizes ??= [];
        var existingTypes = photo.Sizes
            .OfType<TPhotoSize>()
            .Select(s => s.Type)
            .ToHashSet(StringComparer.Ordinal);
        var hasStripped = photo.Sizes.OfType<TPhotoStrippedSize>().Any(s => s.Bytes.Length > 3);
        var missingAnyStandardSize = !existingTypes.Contains("a") ||
                                     !existingTypes.Contains("b") ||
                                     !existingTypes.Contains("c");
        if (hasStripped && !missingAnyStandardSize)
        {
            return;
        }

        // Download the highest-resolution available cover from MinIO.
        var coverPath = Path.Combine(workDir, "cover_source.jpg");
        var downloaded = false;
        foreach (var candidate in new[] { "c", "b", "a", "x", "m", null })
        {
            if (await storedFileStorage.DownloadToFileAsync(photo.Id, coverPath, candidate, cancellationToken) &&
                File.Exists(coverPath) && new FileInfo(coverPath).Length > 0)
            {
                downloaded = true;
                break;
            }
        }

        if (!downloaded)
        {
            return;
        }

        try
        {
            var generated = ProfileAvatarImageHelper.GenerateThumbnails(coverPath, workDir, existingTypes);

            if (!hasStripped && generated.StrippedThumbBytes is { Length: > 3 })
            {
                photo.Sizes.Insert(0, new TPhotoStrippedSize
                {
                    Type = StrippedThumbType,
                    Bytes = generated.StrippedThumbBytes
                });
            }

            foreach (var thumb in generated.Sizes)
            {
                await storedFileStorage.UploadEncryptedFileAsync(photo.Id, thumb.FilePath, cancellationToken,
                    thumb.Type);
                photo.Sizes.Add(new TPhotoSize
                {
                    Type = thumb.Type,
                    W = thumb.Width,
                    H = thumb.Height,
                    Size = thumb.FileSize
                });
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not supplement cover thumbnails for photo {PhotoId}", photo.Id);
        }
    }

    private async Task<long> AssembleVideoViaSaveMediaAsync(IInputFile video, string fileName, long userId)
    {
        var doc = await AssembleVideoDocumentViaSaveMediaAsync(video, fileName, userId);
        return doc.Id;
    }

    private async Task<TDocument> AssembleVideoDocumentViaSaveMediaAsync(IInputFile video, string fileName, long userId)
    {
        var safeName = string.IsNullOrWhiteSpace(fileName) ? "avatar.mp4" : fileName;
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

    private async Task CleanupFailedPhotoObjectsAsync(long photoId)
    {
        foreach (var suffix in new string?[] { null, "a", "b", "c", "m", "x", "u" })
        {
            await storedFileStorage.DeleteObjectAsync(photoId, suffix, CancellationToken.None);
        }
    }

    internal static bool HasMp4Signature(string filePath)
    {
        try
        {
            using var fs = File.OpenRead(filePath);
            Span<byte> header = stackalloc byte[64];
            var read = fs.Read(header);
            if (read < 12)
            {
                return false;
            }

            ReadOnlySpan<byte> ftyp = "ftyp"u8;
            return header[..read].IndexOf(ftyp) >= 0;
        }
        catch
        {
            return false;
        }
    }

    internal static InputFileParts ExtractInputFile(IInputFile inputFile)
    {
        return inputFile switch
        {
            TInputFile f => new InputFileParts(f.Id, f.Parts, f.Name ?? string.Empty, f.Md5Checksum ?? string.Empty, false),
            TInputFileBig b => new InputFileParts(b.Id, b.Parts, b.Name ?? string.Empty, string.Empty, true),
            _ => new InputFileParts(0, 0, string.Empty, string.Empty, false)
        };
    }

    private static string CreateWorkDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"video-avatar-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupWorkDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temp processing folder.
        }
    }

    internal readonly record struct InputFileParts(long FileId, int Parts, string Name, string Md5, bool IsBig);

    private sealed record ProcessedProfileVideo(
        string VideoPath,
        int Width,
        int Height,
        int FileSize,
        double? VideoStartTs);
}
