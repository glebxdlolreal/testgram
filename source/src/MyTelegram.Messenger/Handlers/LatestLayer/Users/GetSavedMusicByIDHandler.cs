using MyTelegram.Messenger.Services.Profile;
using MyTelegram.Schema.Users;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Users;

/// <summary>
/// Check if the passed songs are still pinned to the user's profile, or refresh the file references of songs pinned on a user's profile <a href="https://corefork.telegram.org/api/profile#music">see here »</a> for more info.
/// Possible errors
/// Code Type Description
/// 400 USER_ID_INVALID The provided user ID is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/users.getSavedMusicByID"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetSavedMusicByIDHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IFromMessagePeerResolver fromMessagePeerResolver,
    IUserAppService userAppService,
    IPrivacyAppService privacyAppService,
    ISavedMusicService savedMusicService)
    : RpcResultObjectHandler<MyTelegram.Schema.Users.RequestGetSavedMusicByID, MyTelegram.Schema.Users.ISavedMusic>,
        IObjectHandler
{
    protected override async Task<MyTelegram.Schema.Users.ISavedMusic> HandleCoreAsync(IRequestInput input,
        MyTelegram.Schema.Users.RequestGetSavedMusicByID obj)
    {
        long targetUserId;
        if (obj.Id is TInputUserFromMessage fromMessage)
        {
            targetUserId = await fromMessagePeerResolver.ResolveUserIdAsync(
                input, fromMessage.Peer, fromMessage.MsgId, fromMessage.UserId);
        }
        else
        {
            await accessHashHelper.CheckAccessHashAsync(input, obj.Id);
            targetUserId = peerHelper.GetPeer(obj.Id, input.UserId).PeerId;
        }

        var userReadModel = await userAppService.GetAsync(targetUserId);
        if (userReadModel == null)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        if (targetUserId != input.UserId)
        {
            var allowed = true;
            await privacyAppService.ApplyPrivacyAsync(input.UserId, targetUserId,
                _ => allowed = false,
                [PrivacyType.SavedMusic]);

            if (!allowed)
            {
                return new TSavedMusic
                {
                    Count = 0,
                    Documents = new TVector<IDocument>()
                };
            }
        }

        var requested = new List<(long DocumentId, long AccessHash)>();
        foreach (var inputDoc in obj.Documents)
        {
            if (inputDoc is TInputDocument doc && doc.Id != 0)
            {
                requested.Add((doc.Id, doc.AccessHash));
            }
        }

        if (requested.Count == 0)
        {
            return new TSavedMusic
            {
                Count = 0,
                Documents = new TVector<IDocument>()
            };
        }

        var documents = await savedMusicService.GetByIdsAsync(input, targetUserId, requested);

        return new TSavedMusic
        {
            Count = documents.Count,
            Documents = new TVector<IDocument>(documents)
        };
    }
}
