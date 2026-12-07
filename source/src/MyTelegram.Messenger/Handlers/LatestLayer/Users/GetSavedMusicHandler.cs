using MyTelegram.Messenger.Services.Profile;
using MyTelegram.Schema.Users;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Users;

/// <summary>
/// Get songs <a href="https://corefork.telegram.org/api/profile#music">pinned to the user's profile, see here »</a> for more info.
/// Possible errors
/// Code Type Description
/// 400 USER_ID_INVALID The provided user ID is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/users.getSavedMusic"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class GetSavedMusicHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IFromMessagePeerResolver fromMessagePeerResolver,
    IUserAppService userAppService,
    IPrivacyAppService privacyAppService,
    ISavedMusicService savedMusicService)
    : RpcResultObjectHandler<MyTelegram.Schema.Users.RequestGetSavedMusic, MyTelegram.Schema.Users.ISavedMusic>,
        IObjectHandler
{
    private const int MaxLimit = 100;
    private const int DefaultLimit = 20;

    protected override async Task<MyTelegram.Schema.Users.ISavedMusic> HandleCoreAsync(IRequestInput input,
        MyTelegram.Schema.Users.RequestGetSavedMusic obj)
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

        // privacyKeySavedMusic hides the profile playlist from disallowed viewers. An empty
        // result is the documented outcome here — the official server does not raise an error.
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

        var offset = Math.Max(0, obj.Offset);
        var limit = obj.Limit > 0 ? Math.Min(obj.Limit, MaxLimit) : DefaultLimit;

        var page = await savedMusicService.GetPageAsync(targetUserId, offset, limit);
        var hash = VectorHashHelper.ComputeHash(page.Documents.Select(d => d.Id));

        if (obj.Hash != 0 && obj.Hash == hash)
        {
            return new TSavedMusicNotModified
            {
                Count = page.TotalCount
            };
        }

        return new TSavedMusic
        {
            Count = page.TotalCount,
            Documents = new TVector<IDocument>(page.Documents)
        };
    }
}
