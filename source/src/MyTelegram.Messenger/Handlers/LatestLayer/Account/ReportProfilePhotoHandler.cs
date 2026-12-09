using MongoDB.Bson;
using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Account;

/// <summary>
/// Report a profile photo of a dialog
/// Possible errors
/// Code Type Description
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/account.reportProfilePhoto"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ReportProfilePhotoHandler(
    IMongoDatabase database,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    ILogger<ReportProfilePhotoHandler> logger)
    : RpcResultObjectHandler<MyTelegram.Schema.Account.RequestReportProfilePhoto, IBool>
{
    private const string CollectionName = "profile_photo_reports";

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Account.RequestReportProfilePhoto obj)
    {
        if (obj.Peer is null or TInputPeerEmpty)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        await accessHashHelper.CheckAccessHashAsync(input, obj.Peer!);
        var peer = peerHelper.GetPeer(obj.Peer!, input.UserId);
        if (peer.PeerId == 0)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        if (obj.PhotoId is not TInputPhoto inputPhoto || inputPhoto.Id == 0)
        {
            RpcErrors.RpcErrors400.PhotoIdInvalid.ThrowRpcError();
            return null!;
        }

        var reasonName = obj.Reason?.GetType().Name ?? "Unknown";
        var doc = new BsonDocument
        {
            ["ReporterUserId"] = input.UserId,
            ["PeerType"] = (int)peer.PeerType,
            ["PeerId"] = peer.PeerId,
            ["PhotoId"] = inputPhoto.Id,
            ["Reason"] = reasonName,
            ["Message"] = obj.Message ?? string.Empty,
            ["Date"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };

        await database.GetCollection<BsonDocument>(CollectionName).InsertOneAsync(doc);
        logger.LogInformation(
            "Recorded profile photo report by {ReporterUserId} for {PeerType} {PeerId}, photoId: {PhotoId}, reason: {Reason}",
            input.UserId, peer.PeerType, peer.PeerId, inputPhoto.Id, reasonName);

        return new TBoolTrue();
    }
}
