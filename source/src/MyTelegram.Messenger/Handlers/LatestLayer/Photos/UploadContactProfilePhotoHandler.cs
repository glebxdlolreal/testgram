using MyTelegram.Messenger.Services.Photos;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Photos;

/// <summary>
/// Upload a custom profile picture for a contact, or suggest a new profile picture to a contact.
/// The <code>file</code>, <code>video</code> and <code>video_emoji_markup</code> flags are mutually exclusive.
/// Possible errors
/// Code Type Description
/// 400 CONTACT_MISSING The specified user is not a contact.
/// 400 NEED_ACTION_MISSING Neither suggest nor save was specified.
/// 400 USER_ID_INVALID The provided user ID is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/photos.uploadContactProfilePhoto"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class UploadContactProfilePhotoHandler(
    ICommandBus commandBus,
    IMediaHelper mediaHelper,
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IAccessHashHelper2 accessHashHelper,
    IFromMessagePeerResolver fromMessagePeerResolver,
    IUserAppService userAppService,
    IVideoAvatarService? videoAvatarService = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Photos.RequestUploadContactProfilePhoto, MyTelegram.Schema.Photos.IPhoto>
{
    protected override async Task<MyTelegram.Schema.Photos.IPhoto> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Photos.RequestUploadContactProfilePhoto obj)
    {
        if (!obj.Suggest && !obj.Save)
        {
            ProfileRpcErrors.NeedActionMissing.ThrowRpcError();
        }

        long targetUserId;
        switch (obj.UserId)
        {
            case TInputUser inputUser:
                await accessHashHelper.CheckAccessHashAsync(input, inputUser);
                targetUserId = inputUser.UserId;
                break;
            case TInputUserFromMessage inputUserFromMessage:
                await fromMessagePeerResolver.ResolveUserIdAsync(input, inputUserFromMessage.Peer,
                    inputUserFromMessage.MsgId, inputUserFromMessage.UserId);
                targetUserId = inputUserFromMessage.UserId;
                break;
            default:
                RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
                return null!;
        }

        if (targetUserId <= 0 || targetUserId == input.UserId)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        var targetUser = await userAppService.GetAsync(targetUserId);
        if (PeerKindHelper.IsBotOrSystem(targetUser) || targetUser!.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        var contact = await queryProcessor.ProcessAsync(new GetContactQuery(input.UserId, targetUserId));
        if (contact == null)
        {
            RpcErrors.RpcErrors400.ContactMissing.ThrowRpcError();
        }

        var photoId = 0L;
        IPhoto? photo = null;
        if (obj.File != null || obj.Video != null || obj.VideoEmojiMarkup != null)
        {
            SavePhotoResult r;
            if (videoAvatarService != null)
            {
                r = await videoAvatarService.SaveProfilePhotoAsync(new SaveProfilePhotoInput(
                    input.ReqMsgId,
                    input.UserId,
                    input.UserId,
                    obj.File,
                    obj.Video,
                    obj.VideoStartTs,
                    obj.VideoEmojiMarkup,
                    IsProfilePhoto: false));
            }
            else
            {
                var file = obj.File ?? obj.Video;
                var md5 = string.Empty;
                var parts = 0;
                var name = string.Empty;
                switch (file)
                {
                    case TInputFile inputFile:
                        md5 = inputFile.Md5Checksum;
                        parts = inputFile.Parts;
                        name = inputFile.Name;
                        break;
                    case TInputFileBig inputFileBig:
                        name = inputFileBig.Name;
                        parts = inputFileBig.Parts;
                        break;
                }

                r = await mediaHelper.SavePhotoAsync(
                    input.ReqMsgId,
                    input.UserId,
                    file?.GetFileId() ?? 0L,
                    obj.Video != null,
                    obj.VideoStartTs,
                    parts,
                    name,
                    md5 ?? string.Empty,
                    obj.VideoEmojiMarkup,
                    isProfilePhoto: false);
            }

            photoId = r.PhotoId;
            photo = r.Photo;
        }
        else if (obj.Suggest)
        {
            // Cannot suggest an empty photo.
            RpcErrors.RpcErrors400.PhotoFileMissing.ThrowRpcError();
        }

        var command = new UpdateContactProfilePhotoCommand(
            ContactId.Create(input.UserId, targetUserId),
            input.ToRequestInfo(),
            input.UserId,
            targetUserId,
            photoId,
            obj.Suggest,
            obj.Suggest ? photo : null,
            obj.Save);
        await commandBus.PublishAsync(command);
        return null!;
    }
}
