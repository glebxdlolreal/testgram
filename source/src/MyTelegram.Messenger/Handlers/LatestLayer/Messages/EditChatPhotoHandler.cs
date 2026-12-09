using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Photos;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Changes chat photo and sends a service message on it.
/// Possible errors
/// Code Type Description
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// 400 IMAGE_PROCESS_FAILED Failure while processing image.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 PHOTO_CROP_SIZE_SMALL Photo is too small.
/// 400 PHOTO_EXT_INVALID The extension of the photo is invalid.
/// 400 PHOTO_INVALID Photo invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.editChatPhoto"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class EditChatPhotoHandler(
    IMediaHelper mediaHelper,
    ICommandBus commandBus,
    IRandomHelper randomHelper,
    IChannelAppService channelAppService,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IMongoDatabase mongoDatabase,
    IFileReferenceHelper fileReferenceHelper,
    IVideoAvatarService? videoAvatarService = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestEditChatPhoto, MyTelegram.Schema.IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestEditChatPhoto obj)
    {
        if (obj.ChatId <= 0)
        {
            RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
        }

        var channelReadModel = await channelAppService.GetAsync((long?)obj.ChatId);
        if (channelReadModel == null || channelReadModel.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChatIdInvalid.ThrowRpcError();
        }

        await channelAdminRightsChecker.CheckAdminRightAsync(
            obj.ChatId,
            input.UserId,
            adminRights => adminRights.ChangeInfo,
            RpcErrors.RpcErrors400.ChatAdminRequired);

        IPhoto photo = new TPhotoEmpty();
        long? photoId = null;

        switch (obj.Photo)
        {
            case TInputChatUploadedPhoto uploadedPhoto:
            {
                if (uploadedPhoto.File == null &&
                    uploadedPhoto.Video == null &&
                    uploadedPhoto.VideoEmojiMarkup == null)
                {
                    RpcErrors.RpcErrors400.PhotoFileMissing.ThrowRpcError();
                }

                SavePhotoResult result;
                if (videoAvatarService != null)
                {
                    result = await videoAvatarService.SaveProfilePhotoAsync(new SaveProfilePhotoInput(
                        input.ReqMsgId,
                        input.UserId,
                        input.UserId,
                        uploadedPhoto.File,
                        uploadedPhoto.Video,
                        uploadedPhoto.VideoStartTs,
                        uploadedPhoto.VideoEmojiMarkup,
                        IsProfilePhoto: false));
                }
                else
                {
                    var file = uploadedPhoto.File ?? uploadedPhoto.Video;
                    long fileId = 0;
                    var parts = 0;
                    var md5 = string.Empty;
                    var name = string.Empty;
                    switch (file)
                    {
                        case TInputFile inputFile:
                            fileId = inputFile.Id;
                            parts = inputFile.Parts;
                            name = inputFile.Name;
                            md5 = inputFile.Md5Checksum;
                            break;
                        case TInputFileBig inputFileBig:
                            fileId = inputFileBig.Id;
                            parts = inputFileBig.Parts;
                            name = inputFileBig.Name;
                            break;
                    }

                    result = await mediaHelper.SavePhotoAsync(
                        input.ReqMsgId,
                        input.UserId,
                        fileId,
                        uploadedPhoto.Video != null,
                        uploadedPhoto.VideoStartTs,
                        parts,
                        name,
                        md5,
                        uploadedPhoto.VideoEmojiMarkup);
                }

                photoId = result.PhotoId;
                photo = result.Photo;
                break;
            }
            case TInputChatPhoto inputChatPhoto:
            {
                long fileId = 0;
                switch (inputChatPhoto.Id)
                {
                    case TInputPhoto inputPhoto:
                        fileReferenceHelper.Check(inputPhoto.FileReference.Span, AccessHashType.Photo, inputPhoto.Id);
                        fileId = inputPhoto.Id;
                        break;
                    case TInputPhotoEmpty:
                        if (!channelReadModel!.PhotoId.HasValue)
                        {
                            RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
                        }
                        break;
                    default:
                        RpcErrors.RpcErrors400.PhotoInvalid.ThrowRpcError();
                        break;
                }

                var result = await mediaHelper.SavePhotoAsync(
                    input.ReqMsgId,
                    input.UserId,
                    fileId,
                    false,
                    0,
                    0,
                    string.Empty,
                    string.Empty);
                photoId = result.PhotoId;
                photo = result.Photo;
                break;
            }
            case TInputChatPhotoEmpty:
            {
                if (!channelReadModel!.PhotoId.HasValue)
                {
                    RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
                }

                var result = await mediaHelper.SavePhotoAsync(
                    input.ReqMsgId,
                    input.UserId,
                    0,
                    false,
                    0,
                    0,
                    string.Empty,
                    string.Empty);
                photoId = result.PhotoId;
                photo = result.Photo;
                break;
            }
            default:
                RpcErrors.RpcErrors400.PhotoInvalid.ThrowRpcError();
                break;
        }

        IPhoto prevPhoto = channelReadModel!.PhotoId.HasValue
            ? new TPhoto { Id = channelReadModel.PhotoId.Value, FileReference = [], Sizes = [] }
            : new TPhotoEmpty();

        await AdminLogHelper.LogChangePhoto(mongoDatabase, obj.ChatId, input.UserId, prevPhoto, photo);

        var command = new EditChannelPhotoCommand(
            ChannelId.Create(obj.ChatId),
            input.ToRequestInfo(),
            photoId,
            new TMessageActionChatEditPhoto { Photo = photo },
            randomHelper.NextInt64());
        await commandBus.PublishAsync(command);

        return null!;
    }
}
