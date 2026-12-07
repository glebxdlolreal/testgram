using MyTelegram.Schema.Photos;
using IPhoto = MyTelegram.Schema.IPhoto;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Photos;

/// <summary>
/// Returns the list of user photos with pagination (<c>offset</c>, <c>max_id</c>, <c>limit</c>).
/// Possible errors
/// Code Type Description
/// 400 MAX_ID_INVALID The provided max ID is invalid.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 USER_ID_INVALID The provided user ID is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/photos.getUserPhotos"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class GetUserPhotosHandler(
    IQueryProcessor queryProcessor,
    IUserAppService userAppService,
    IUserConverterService userConverterService,
    IPhotoAppService photoAppService,
    ILayeredService<IPhotoConverter> photoLayeredService,
    IPrivacyAppService privacyAppService,
    IAccessHashHelper2 accessHashHelper,
    IFromMessagePeerResolver fromMessagePeerResolver,
    IPeerHelper peerHelper,
    IBlockCacheAppService blockCacheAppService)
    : RpcResultObjectHandler<Schema.Photos.RequestGetUserPhotos, Schema.Photos.IPhotos>
{
    private const int DefaultLimit = 100;
    private const int MaxLimit = 100;

    protected override async Task<Schema.Photos.IPhotos> HandleCoreAsync(IRequestInput input, Schema.Photos.RequestGetUserPhotos obj)
    {
        if (obj.MaxId < 0)
        {
            RpcErrors.RpcErrors400.MaxIdInvalid.ThrowRpcError();
        }

        if (obj.UserId is TInputUserFromMessage inputUserFromMessage)
        {
            await fromMessagePeerResolver.ResolveUserIdAsync(input, inputUserFromMessage.Peer,
                inputUserFromMessage.MsgId, inputUserFromMessage.UserId);
        }
        else if (obj.UserId is TInputUser)
        {
            await accessHashHelper.CheckAccessHashAsync(input, obj.UserId);
        }
        else if (obj.UserId is TInputUserEmpty)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        var peer = peerHelper.GetPeer(obj.UserId, input.UserId);
        var userReadModel = await userAppService.GetAsync(peer.PeerId);
        if (userReadModel == null)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        if (userReadModel!.IsDeleted == true)
        {
            return new TPhotos
            {
                Photos = [],
                Users = new TVector<IUser>()
            };
        }

        var user = await userConverterService.GetUserAsync(input, peer.PeerId, skipSetContactProperties: false,
            skipPrivacy: false, layer: input.Layer);
        var users = new TVector<IUser>(user);

        // Peers in the target's main blocklist cannot view any of the target's profile or fallback photos.
        // See https://corefork.telegram.org/api/block
        if (peer.PeerId != input.UserId && await blockCacheAppService.IsBlockedAsync(peer.PeerId, input.UserId))
        {
            return new TPhotos
            {
                Photos = [],
                Users = users
            };
        }

        var hiddenByPrivacy = false;
        if (peer.PeerId != input.UserId)
        {
            await privacyAppService.ApplyPrivacyAsync(input.UserId, peer.PeerId, _ =>
            {
                hiddenByPrivacy = true;
            }, [PrivacyType.ProfilePhoto]);
        }

        var photoConverter = photoLayeredService.GetConverter(input.Layer);
        if (hiddenByPrivacy)
        {
            var fallbackPhotos = new List<IPhoto>();
            if (userReadModel.FallbackPhotoId.HasValue)
            {
                var fallback = await photoAppService.GetAsync(userReadModel.FallbackPhotoId.Value);
                if (fallback != null && (obj.MaxId == 0 || fallback.PhotoId < obj.MaxId) && obj.Offset <= 0)
                {
                    fallbackPhotos.Add(photoConverter.ToPhoto(fallback));
                }
            }

            return new TPhotos
            {
                Photos = [.. fallbackPhotos],
                Users = users
            };
        }

        var photoReadModels = await queryProcessor.ProcessAsync(new GetUserProfilePhotosQuery(peer.PeerId));
        if (photoReadModels.Count == 0)
        {
            return new TPhotos
            {
                Photos = [],
                Users = users
            };
        }

        // Exclude a distinct fallback photo from the main profile album; order newest first with active photo at index 0.
        var fallbackOnlyId = userReadModel.FallbackPhotoId.HasValue &&
                             userReadModel.FallbackPhotoId != userReadModel.ProfilePhotoId
            ? userReadModel.FallbackPhotoId.Value
            : (long?)null;

        var ordered = photoReadModels
            .Where(p => !fallbackOnlyId.HasValue || p.PhotoId != fallbackOnlyId.Value)
            .OrderByDescending(p => p.Date)
            .ThenByDescending(p => p.PhotoId)
            .ToList();

        if (userReadModel.ProfilePhotoId.HasValue)
        {
            var mainIdx = ordered.FindIndex(p => p.PhotoId == userReadModel.ProfilePhotoId.Value);
            if (mainIdx > 0)
            {
                var main = ordered[mainIdx];
                ordered.RemoveAt(mainIdx);
                ordered.Insert(0, main);
            }
        }

        var totalCount = ordered.Count;
        IEnumerable<IPhotoReadModel> filtered = ordered;
        if (obj.MaxId > 0)
        {
            var maxIdx = ordered.FindIndex(p => p.PhotoId == obj.MaxId);
            filtered = maxIdx >= 0
                ? ordered.Skip(maxIdx + 1)
                : ordered.Where(p => p.PhotoId < obj.MaxId);
        }

        var offset = Math.Max(0, obj.Offset);
        var limit = obj.Limit > 0 ? Math.Min(obj.Limit, MaxLimit) : DefaultLimit;
        var page = filtered.Skip(offset).Take(limit).Select(photoConverter.ToPhoto).ToList();

        if (totalCount > page.Count)
        {
            return new TPhotosSlice
            {
                Count = totalCount,
                Photos = [.. page],
                Users = users
            };
        }

        return new TPhotos
        {
            Photos = [.. page],
            Users = users
        };
    }
}
