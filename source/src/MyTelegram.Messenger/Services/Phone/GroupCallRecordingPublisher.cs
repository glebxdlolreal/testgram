using System.Security.Cryptography;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Interfaces;
using MyTelegram.Messenger.Services.VideoProcessing;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Services.Phone;

/// <summary>
/// Uploads a completed group-call recording (audio Ogg/Opus from the SFU or muxed stream) via
/// <see cref="IStoredFileStorage"/> + <see cref="IMediaHelper"/> and delivers it to the recording
/// admin's Saved Messages (<c>PeerType.Self</c>).
/// </summary>
public interface IGroupCallRecordingPublisher
{
    Task<bool> PublishRecordingToSavedMessagesAsync(
        IRequestInput input,
        GroupCallDocument groupCall,
        long recordAdminUserId,
        string? recordingId,
        string? title,
        bool video,
        int? recordStartDate,
        GroupCallRecordingStopResult? stopResult,
        CancellationToken cancellationToken = default);
}

public sealed class GroupCallRecordingPublisher(
    IMongoDatabase mongoDatabase,
    IGroupCallMediaServer mediaServer,
    IStoredFileStorage storedFileStorage,
    IMediaHelper mediaHelper,
    IMessageAppService messageAppService,
    IAccessHashHelper2 accessHashHelper2,
    IFileReferenceHelper fileReferenceHelper,
    ILogger<GroupCallRecordingPublisher> logger)
    : IGroupCallRecordingPublisher, ITransientDependency
{
    private const int FilePartChunkSize = 512 * 1024;

    public async Task<bool> PublishRecordingToSavedMessagesAsync(
        IRequestInput input,
        GroupCallDocument groupCall,
        long recordAdminUserId,
        string? recordingId,
        string? title,
        bool video,
        int? recordStartDate,
        GroupCallRecordingStopResult? stopResult,
        CancellationToken cancellationToken = default)
    {
        var effectiveRecordingId = stopResult?.RecordingId ?? recordingId;
        if (string.IsNullOrWhiteSpace(effectiveRecordingId))
        {
            return false;
        }

        var bytes = await mediaServer.DownloadRecordingAsync(groupCall.CallId, effectiveRecordingId, cancellationToken);
        if (bytes is not { Length: > 0 })
        {
            logger.LogInformation(
                "No recorded media bytes available for group call {CallId} (recording {RecordingId})",
                groupCall.CallId,
                effectiveRecordingId);
            await mediaServer.DeleteRecordingAsync(groupCall.CallId, effectiveRecordingId, cancellationToken);
            return false;
        }

        var now = GroupCallStateHelper.CurrentDate();
        var durationSeconds = stopResult?.DurationSeconds is > 0
            ? stopResult.DurationSeconds
            : Math.Max(1, recordStartDate.HasValue ? now - recordStartDate.Value : 1);
        var mimeType = !string.IsNullOrWhiteSpace(stopResult?.MimeType)
            ? stopResult.MimeType
            : (video ? "video/mp4" : "audio/ogg");
        var extension = mimeType.Contains("mp4", StringComparison.OrdinalIgnoreCase) ? "mp4" : "ogg";
        var displayTitle = !string.IsNullOrWhiteSpace(title)
            ? title.Trim()
            : (!string.IsNullOrWhiteSpace(groupCall.Title) ? groupCall.Title.Trim() : $"Call {groupCall.CallId}");
        var safeFileName = SanitizeFileName($"{displayTitle}-{now}.{extension}");
        var fileId = GeneratePositiveId();
        var tempPath = Path.Combine(Path.GetTempPath(), $"tg-call-rec-{fileId}-{Guid.NewGuid():N}.{extension}");

        try
        {
            await File.WriteAllBytesAsync(tempPath, bytes, cancellationToken);
            await storedFileStorage.UploadFileAsync(fileId, tempPath, cancellationToken);

            // Stage chunks in file_parts so messenger download fallback and upload.getFileHashes can also read it.
            var partsCount = await StageFilePartsAsync(recordAdminUserId, fileId, bytes, cancellationToken);
            var md5 = Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();

            var attributes = BuildAttributes(safeFileName, displayTitle, durationSeconds, video);
            var inputMedia = new TInputMediaUploadedDocument
            {
                File = new TInputFile
                {
                    Id = fileId,
                    Parts = partsCount,
                    Name = safeFileName,
                    Md5Checksum = md5
                },
                MimeType = mimeType,
                Attributes = attributes
            };

            IMessageMedia? savedMedia = null;
            try
            {
                savedMedia = await mediaHelper.SaveMediaAsync(inputMedia, recordAdminUserId);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "IMediaHelper.SaveMediaAsync failed for call recording {CallId}; falling back to direct TMessageMediaDocument",
                    groupCall.CallId);
            }

            if (savedMedia is not TMessageMediaDocument { Document: TDocument { Id: > 0 } })
            {
                var accessHash = accessHashHelper2.GenerateAccessHash(
                    recordAdminUserId,
                    input.AccessHashKeyId,
                    fileId,
                    AccessHashType.Document);
                var fileReference = fileReferenceHelper.Create(AccessHashType.Document, fileId);
                savedMedia = new TMessageMediaDocument
                {
                    Document = new TDocument
                    {
                        Id = fileId,
                        AccessHash = accessHash,
                        FileReference = fileReference,
                        Date = now,
                        MimeType = mimeType,
                        Size = bytes.Length,
                        DcId = MyTelegramConsts.MediaDcId,
                        Thumbs = new TVector<IPhotoSize>(),
                        VideoThumbs = new TVector<IVideoSize>(),
                        Attributes = attributes
                    }
                };
            }

            var caption = string.IsNullOrWhiteSpace(title)
                ? $"Group call recording ({displayTitle})"
                : title;

            var sendInput = new SendMessageInput(
                input.ToRequestInfo() with { ReqMsgId = 0, UserId = recordAdminUserId },
                recordAdminUserId,
                new Peer(PeerType.Self, recordAdminUserId),
                caption,
                Random.Shared.NextInt64(),
                media: savedMedia,
                sendMessageType: SendMessageType.Media,
                messageType: MessageType.Document);

            await messageAppService.SendMessageAsync([sendInput]);
            logger.LogInformation(
                "Delivered group call {CallId} recording ({Bytes} bytes, {Duration}s) as file {FileId} to user {UserId} Saved Messages",
                groupCall.CallId,
                bytes.Length,
                durationSeconds,
                fileId,
                recordAdminUserId);
            return true;
        }
        finally
        {
            await mediaServer.DeleteRecordingAsync(groupCall.CallId, effectiveRecordingId, cancellationToken);
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private async Task<int> StageFilePartsAsync(long userId, long fileId, byte[] bytes, CancellationToken cancellationToken)
    {
        var collection = mongoDatabase.GetCollection<BsonDocument>("file_parts");
        var partIndex = 0;
        for (var offset = 0; offset < bytes.Length; offset += FilePartChunkSize)
        {
            var count = Math.Min(FilePartChunkSize, bytes.Length - offset);
            var chunk = new byte[count];
            Buffer.BlockCopy(bytes, offset, chunk, 0, count);
            var doc = new BsonDocument
            {
                ["UserId"] = userId,
                ["FileId"] = fileId,
                ["FilePart"] = partIndex,
                ["Size"] = count,
                ["Bytes"] = new BsonBinaryData(chunk)
            };
            await collection.InsertOneAsync(doc, cancellationToken: cancellationToken);
            partIndex++;
        }

        return Math.Max(1, partIndex);
    }

    private static TVector<IDocumentAttribute> BuildAttributes(string fileName, string title, int durationSeconds, bool video)
    {
        var list = new TVector<IDocumentAttribute>();
        if (video)
        {
            list.Add(new TDocumentAttributeVideo
            {
                Duration = durationSeconds,
                W = 1280,
                H = 720,
                SupportsStreaming = true
            });
        }
        else
        {
            list.Add(new TDocumentAttributeAudio
            {
                Voice = false,
                Duration = durationSeconds,
                Title = title,
                Performer = "Group Call Recording"
            });
        }

        list.Add(new TDocumentAttributeFilename { FileName = fileName });
        return list;
    }

    private static long GeneratePositiveId()
    {
        var bytes = new byte[8];
        RandomNumberGenerator.Fill(bytes);
        var id = BitConverter.ToInt64(bytes, 0) & long.MaxValue;
        return id == 0 ? 1 : id;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray();
        return new string(chars);
    }
}
