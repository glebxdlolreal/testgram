using MyTelegram.Messenger.Services.Takeout;
using MyTelegram.Schema.Extensions;

namespace MyTelegram.Messenger.QueryServer.Services;

/// <summary>
/// Bridges <c>invokeWithTakeout(upload.getFile(...))</c> from the query-server handler back onto
/// <see cref="IFileDownloadLaneRouter"/> so the closed file-server answers the caller's
/// <c>ReqMsgId</c> directly from MinIO.
/// </summary>
internal sealed class TakeoutFileForwarder(IFileDownloadLaneRouter fileDownloadLaneRouter) : ITakeoutFileForwarder
{
    public Task ForwardAsync(IRequestInput input, MyTelegram.Schema.Upload.RequestGetFile request)
    {
        var downloadEvent = new DownloadDataReceivedEvent(
            input.ConnectionId,
            input.ConnectionType,
            input.RequestId,
            request.ConstructorId,
            input.UserId,
            input.ReqMsgId,
            input.SeqNumber,
            input.AuthKeyId,
            input.PermAuthKeyId,
            request.ToBytes(),
            input.Layer,
            input.Date,
            input.DeviceType,
            input.ClientIp,
            input.SessionId,
            input.AccessHashKeyId,
            input.InvokeAfterMsgId,
            input.DcId,
            input.TakeoutId);

        return fileDownloadLaneRouter.ForwardAsync(downloadEvent);
    }
}
