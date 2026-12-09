using MongoDB.Driver;
using MyTelegram.Messenger.Services.Phone;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Phone;
/// <summary>
/// Possible errors
/// Code Type Description
/// 400 GROUPCALL_INVALID The specified group call is invalid.
/// 400 SEND_AS_PEER_INVALID You can't send messages as the specified peer.
/// <para><c>See <a href="https://corefork.telegram.org/method/phone.saveDefaultSendAs"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SaveDefaultSendAsHandler(
    IMongoDatabase mongoDatabase,
    IAccessHashHelper2 accessHashHelper2,
    IPeerHelper peerHelper,
    IChannelAdminRightsChecker channelAdminRightsChecker)
    : RpcResultObjectHandler<MyTelegram.Schema.Phone.RequestSaveDefaultSendAs, IBool>, IObjectHandler
{
    private readonly IMongoCollection<GroupCallDocument> _groupCallCollection =
        mongoDatabase.GetCollection<GroupCallDocument>("group_calls");
    private readonly IMongoCollection<GroupCallUserSendAsDocument> _userSendAsCollection =
        mongoDatabase.GetCollection<GroupCallUserSendAsDocument>("group_call_user_send_as");

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Phone.RequestSaveDefaultSendAs obj)
    {
        var filter = GroupCallStateHelper.Filter(obj.Call, input, accessHashHelper2);
        var groupCall = await _groupCallCollection.Find(filter).FirstOrDefaultAsync();
        if (groupCall == null || !groupCall.Active)
        {
            RpcErrors.RpcErrors400.GroupcallInvalid.ThrowRpcError();
            return null!;
        }

        var sendAs = GroupCallStateHelper.NormalizeSelf(peerHelper.GetPeer(obj.SendAs, input.UserId));
        if (sendAs == null)
        {
            RpcErrors.RpcErrors400.SendAsPeerInvalid.ThrowRpcError();
            return null!;
        }

        await GroupCallStateHelper.EnsureAuthorizedPeerIdentityAsync(
            sendAs,
            input.UserId,
            channelAdminRightsChecker,
            RpcErrors.RpcErrors400.SendAsPeerInvalid);

        var document = new GroupCallUserSendAsDocument
        {
            Id = $"{groupCall.CallId}:{input.UserId}",
            CallId = groupCall.CallId,
            UserId = input.UserId,
            SendAsPeerId = sendAs.PeerId,
            SendAsPeerType = (int)sendAs.PeerType,
            Date = GroupCallStateHelper.CurrentDate()
        };

        await _userSendAsCollection.ReplaceOneAsync(
            saved => saved.Id == document.Id,
            document,
            new ReplaceOptions { IsUpsert = true });

        return new TBoolTrue();
    }
}
