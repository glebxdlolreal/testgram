using MongoDB.Driver;
using MyTelegram.Messenger.Services.HistoryImport;
using MyTelegram.Messenger.Services.Phone;
using MyTelegram.Messenger.Services.VideoProcessing;
using MyTelegram.Schema;
using MyTelegram.Services.Services;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Phone;
/// <summary>
/// Save phone call debug information
/// Possible errors
/// Code Type Description
/// 400 CALL_PEER_INVALID The provided call peer object is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/phone.saveCallLog"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SaveCallLogHandler(
    IMongoDatabase mongoDatabase,
    IAccessHashHelper2 accessHashHelper2,
    IStoredFileStorage? storedFileStorage = null,
    ILogger<SaveCallLogHandler>? logger = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Phone.RequestSaveCallLog, IBool>
{
    private const long MaxCallLogBytes = 16 * 1024 * 1024;
    private const int InlineStorageLimitBytes = 1024 * 1024;

    private readonly IMongoCollection<CallSessionDocument> _callCollection =
        mongoDatabase.GetCollection<CallSessionDocument>("call_sessions");
    private readonly IMongoCollection<CallLogDocument> _callLogCollection =
        mongoDatabase.GetCollection<CallLogDocument>("call_logs");

    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Phone.RequestSaveCallLog obj)
    {
        if (obj.Peer is not TInputPhoneCall inputPhoneCall)
        {
            RpcErrors.RpcErrors400.CallPeerInvalid.ThrowRpcError();
            return new TBoolTrue();
        }

        var filter = Builders<CallSessionDocument>.Filter.Eq(s => s.CallId, inputPhoneCall.Id);
        var session = await _callCollection.Find(filter).FirstOrDefaultAsync();
        if (session == null ||
            (!session.HasAccessHashForUser(input.UserId, inputPhoneCall.AccessHash) &&
             !await accessHashHelper2.IsAccessHashValidAsync(input, inputPhoneCall.Id, inputPhoneCall.AccessHash, AccessHashType.Call)) ||
            (session.CallerId != input.UserId && session.CalleeId != input.UserId) ||
            session.State != CallSessionStates.Discarded)
        {
            RpcErrors.RpcErrors400.CallPeerInvalid.ThrowRpcError();
            return new TBoolTrue();
        }

        long fileId;
        int fileParts;
        string? fileName;
        string? md5Checksum;
        UpdateDefinition<CallSessionDocument>? update;
        switch (obj.File)
        {
            case TInputFile file:
                fileId = file.Id;
                fileParts = file.Parts;
                fileName = file.Name;
                md5Checksum = file.Md5Checksum;
                update = Builders<CallSessionDocument>.Update
                    .Set(s => s.LogFileId, file.Id)
                    .Set(s => s.LogFileParts, file.Parts)
                    .Set(s => s.LogFileName, file.Name)
                    .Set(s => s.LogFileMd5Checksum, file.Md5Checksum);
                break;
            case TInputFileBig file:
                fileId = file.Id;
                fileParts = file.Parts;
                fileName = file.Name;
                md5Checksum = null;
                update = Builders<CallSessionDocument>.Update
                    .Set(s => s.LogFileId, file.Id)
                    .Set(s => s.LogFileParts, file.Parts)
                    .Set(s => s.LogFileName, file.Name)
                    .Unset(s => s.LogFileMd5Checksum);
                break;
            default:
                RpcErrors.RpcErrors400.CallPeerInvalid.ThrowRpcError();
                return new TBoolTrue();
        }

        // Read uploaded call log bytes staged via upload.saveFilePart / saveBigFilePart (or object store).
        var logBytes = await UploadedFileReader.ReadAsync(mongoDatabase, input.UserId, obj.File, MaxCallLogBytes);
        var storedInObjectStore = false;

        if (logBytes is { Length: > 0 })
        {
            if (logBytes.Length > InlineStorageLimitBytes && storedFileStorage != null)
            {
                var tempPath = Path.Combine(Path.GetTempPath(), $"call-log-{session.CallId}-{fileId}-{Guid.NewGuid():N}.bin");
                try
                {
                    await File.WriteAllBytesAsync(tempPath, logBytes);
                    await storedFileStorage.UploadFileAsync(fileId, tempPath);
                    storedInObjectStore = true;
                }
                catch (Exception ex)
                {
                    logger?.LogWarning(ex, "Failed to offload large call log {FileId} for call {CallId} to object store",
                        fileId, session.CallId);
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tempPath)) File.Delete(tempPath);
                    }
                    catch
                    {
                        // Ignore cleanup error.
                    }
                }
            }

            var logDoc = new CallLogDocument
            {
                Id = $"{session.CallId}:{input.UserId}",
                CallId = session.CallId,
                UserId = input.UserId,
                FileId = fileId,
                FileName = fileName,
                Md5Checksum = md5Checksum,
                Size = logBytes.Length,
                StoredInObjectStore = storedInObjectStore,
                Bytes = storedInObjectStore ? null : logBytes,
                Date = GroupCallStateHelper.CurrentDate()
            };

            await _callLogCollection.ReplaceOneAsync(
                d => d.Id == logDoc.Id,
                logDoc,
                new ReplaceOptions { IsUpsert = true });

            await UploadedFileReader.DeletePartsAsync(mongoDatabase, input.UserId, obj.File);
        }

        await _callCollection.UpdateOneAsync(filter, update);

        return new TBoolTrue();
    }
}
