using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Reports listening duration metrics for an audio/music document.
/// Possible errors
/// Code Type Description
/// 400 DOCUMENT_INVALID The specified document is invalid.
/// 400 SECONDS_INVALID Invalid duration provided.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.reportMusicListen"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ReportMusicListenHandler(
    IAccessHashHelper2 accessHashHelper2,
    IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestReportMusicListen, IBool>
{
    public const string CollectionName = "music_listen_metrics";

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestReportMusicListen obj)
    {
        if (obj.Id is not TInputDocument { Id: > 0 } inputDocument)
        {
            RpcErrors.RpcErrors400.DocumentInvalid.ThrowRpcError();
            return null!;
        }

        await accessHashHelper2.CheckAccessHashAsync(
            input,
            inputDocument.Id,
            inputDocument.AccessHash,
            AccessHashType.Document);

        if (obj.ListenedDuration <= 0)
        {
            RpcErrors.RpcErrors400.SecondsInvalid.ThrowRpcError();
        }

        var metric = new BsonDocument
        {
            ["user_id"] = input.UserId,
            ["document_id"] = inputDocument.Id,
            ["listened_duration"] = obj.ListenedDuration,
            ["date"] = CurrentDate,
            ["created_at"] = DateTime.UtcNow
        };
        var collection = mongoDatabase.GetCollection<BsonDocument>(CollectionName);
        if (input.ReqMsgId == 0)
            await collection.InsertOneAsync(metric);
        else
            await collection.ReplaceOneAsync(new BsonDocument("_id", $"{input.UserId}:{input.SessionId}:{input.ReqMsgId}"),
                metric, new ReplaceOptions { IsUpsert = true });

        return new TBoolTrue();
    }
}
