using MongoDB.Driver;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Photos;

/// <summary>
/// Installs a previously uploaded photo as a profile photo (or clears it with <c>inputPhotoEmpty</c>).
/// Possible errors
/// Code Type Description
/// 400 ALBUM_PHOTOS_TOO_MANY You have uploaded too many profile photos, delete some before retrying.
/// 400 BOT_FALLBACK_UNSUPPORTED The fallback flag can't be set for bots.
/// 400 BOT_INVALID This is not a valid bot.
/// 400 FILE_PARTS_INVALID The number of file parts is invalid.
/// 400 IMAGE_PROCESS_FAILED Failure while processing image.
/// 400 LOCATION_INVALID The provided location is invalid.
/// 400 PHOTO_CROP_SIZE_SMALL Photo is too small.
/// 400 PHOTO_EXT_INVALID The extension of the photo is invalid.
/// 400 PHOTO_ID_INVALID Photo ID invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/photos.updateProfilePhoto"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class UpdateProfilePhotoHandler(
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IAccessHashHelper2 accessHashHelper,
    IPeerHelper peerHelper,
    IUserAppService userAppService,
    IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Photos.RequestUpdateProfilePhoto, MyTelegram.Schema.Photos.IPhoto>
{
    protected override async Task<MyTelegram.Schema.Photos.IPhoto> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Photos.RequestUpdateProfilePhoto obj)
    {
        var targetUserId = input.UserId;
        if (obj.Bot != null)
        {
            if (obj.Fallback)
            {
                RpcErrors.RpcErrors400.BotFallbackUnsupported.ThrowRpcError();
            }

            targetUserId = await UploadProfilePhotoHandler.ResolveOwnedBotUserIdAsync(
                input, obj.Bot, accessHashHelper, peerHelper, userAppService, mongoDatabase);
        }

        long? photoId = null;
        switch (obj.Id)
        {
            case TInputPhoto inputPhoto:
                var photos = await queryProcessor.ProcessAsync(new GetPhotoListQuery(targetUserId, [inputPhoto.Id]));
                var matched = photos.FirstOrDefault(p => p.PhotoId == inputPhoto.Id);
                if (matched == null || (inputPhoto.AccessHash != 0 &&
                    !await accessHashHelper.IsAccessHashValidAsync(input, inputPhoto.Id, inputPhoto.AccessHash, AccessHashType.Photo)))
                {
                    RpcErrors.RpcErrors400.PhotoIdInvalid.ThrowRpcError();
                }

                photoId = inputPhoto.Id;
                break;
            case TInputPhotoEmpty:
            case null:
                photoId = null;
                break;
            default:
                RpcErrors.RpcErrors400.PhotoIdInvalid.ThrowRpcError();
                break;
        }

        var command = new UpdateProfilePhotoCommand(UserId.Create(targetUserId), input.ToRequestInfo(), photoId, obj.Fallback);
        await commandBus.PublishAsync(command);
        return null!;
    }
}
