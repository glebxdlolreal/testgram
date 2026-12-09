namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Photos;

/// <summary>
/// Change the photo of a <a href="https://corefork.telegram.org/api/channel">channel/supergroup</a>
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 403 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// 403 CHAT_WRITE_FORBIDDEN You can't write in this chat.
/// 400 FILE_PARTS_INVALID The number of file parts is invalid.
/// 400 FILE_REFERENCE_INVALID The specified <a href="https://corefork.telegram.org/api/file-references">file reference</a> is invalid.
/// 400 IMAGE_PROCESS_FAILED Failure while processing image.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 PHOTO_CROP_SIZE_SMALL Photo is too small.
/// 400 PHOTO_EXT_INVALID The extension of the photo is invalid.
/// 400 PHOTO_FILE_MISSING Profile photo file missing.
/// 400 PHOTO_INVALID Photo invalid.
/// 400 STICKER_MIME_INVALID The specified sticker MIME type is invalid.
/// 400 VIDEO_FILE_INVALID The specified video file is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.editPhoto"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class EditPhotoHandler(
    IMediaHelper mediaHelper,
    ICommandBus commandBus,
    IRandomHelper randomHelper,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IMongoDatabase mongoDatabase,
    IQueryProcessor queryProcessor,
    IFileReferenceHelper fileReferenceHelper,
    IVideoAvatarService? videoAvatarService = null,
    IChannelInputResolver? channelInputResolver = null,
    IPhotoAppService? photoAppService = null,
    ILayeredService<IPhotoConverter>? layeredPhotoService = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestEditPhoto, MyTelegram.Schema.IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestEditPhoto obj)
    {
        long channelId;
        if (channelInputResolver != null)
        {
            channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        }
        else if (obj.Channel is TInputChannel inputChannel)
        {
            channelId = inputChannel.ChannelId;
        }
        else
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return null!;
        }

        await channelAdminRightsChecker.CheckAdminRightAsync(channelId, input.UserId, adminRights => adminRights.ChangeInfo);
        IPhoto photo = new TPhotoEmpty();
        long? photoId = null;
        IMessageAction messageAction;

        switch (obj.Photo)
        {
            case Schema.TInputChatUploadedPhoto inputChatUploadedPhoto1:
            {
                if (inputChatUploadedPhoto1.File == null &&
                    inputChatUploadedPhoto1.Video == null &&
                    inputChatUploadedPhoto1.VideoEmojiMarkup == null)
                {
                    RpcErrors.RpcErrors400.PhotoFileMissing.ThrowRpcError();
                }

                SavePhotoResult r;
                if (videoAvatarService != null)
                {
                    r = await videoAvatarService.SaveProfilePhotoAsync(new SaveProfilePhotoInput(
                        input.ReqMsgId,
                        input.UserId,
                        input.UserId,
                        inputChatUploadedPhoto1.File,
                        inputChatUploadedPhoto1.Video,
                        inputChatUploadedPhoto1.VideoStartTs,
                        inputChatUploadedPhoto1.VideoEmojiMarkup,
                        IsProfilePhoto: false));
                }
                else
                {
                    var file = inputChatUploadedPhoto1.File ?? inputChatUploadedPhoto1.Video;
                    long fileId = 0;
                    var parts = 0;
                    var md5 = string.Empty;
                    var name = string.Empty;
                    switch (file)
                    {
                        case TInputFile tInputFile:
                            fileId = tInputFile.Id;
                            parts = tInputFile.Parts;
                            name = tInputFile.Name;
                            md5 = tInputFile.Md5Checksum;
                            break;
                        case TInputFileBig tInputFileBig:
                            fileId = tInputFileBig.Id;
                            parts = tInputFileBig.Parts;
                            name = tInputFileBig.Name;
                            break;
                    }

                    r = await mediaHelper.SavePhotoAsync(
                        input.ReqMsgId,
                        input.UserId,
                        fileId,
                        inputChatUploadedPhoto1.Video != null,
                        inputChatUploadedPhoto1.VideoStartTs,
                        parts,
                        name,
                        md5,
                        inputChatUploadedPhoto1.VideoEmojiMarkup);
                }

                photoId = r.PhotoId;
                photo = r.Photo;
                messageAction = new TMessageActionChatEditPhoto { Photo = photo };
                break;
            }
            case TInputChatPhoto { Id: TInputPhoto inputPhoto }:
            {
                // channels.editPhoto is the one profile-photo method whose documented error list
                // carries FILE_REFERENCE_INVALID.
                // See https://corefork.telegram.org/api/file-references
                fileReferenceHelper.Check(inputPhoto.FileReference.Span, AccessHashType.Photo,
                    inputPhoto.Id);

                if (photoAppService != null && layeredPhotoService != null)
                {
                    // Reuse an existing photo, nothing has to be uploaded
                    var photoReadModel = await photoAppService.GetAsync((long?)inputPhoto.Id);
                    if (photoReadModel == null)
                    {
                        RpcErrors.RpcErrors400.PhotoInvalid.ThrowRpcError();
                    }

                    photoId = photoReadModel!.PhotoId;
                    photo = layeredPhotoService.GetConverter(input.Layer).ToPhoto(photoReadModel);
                }
                else
                {
                    var r = await mediaHelper.SavePhotoAsync(input.ReqMsgId, input.UserId, inputPhoto.Id, false, 0, 0,
                        string.Empty, string.Empty);
                    photoId = r.PhotoId;
                    photo = r.Photo;
                }

                messageAction = new TMessageActionChatEditPhoto { Photo = photo };
                break;
            }
            case TInputChatPhoto { Id: TInputPhotoEmpty }:
            case TInputChatPhotoEmpty:
            {
                // Remove the current photo
                photoId = null;
                photo = new TPhotoEmpty();
                messageAction = new TMessageActionChatDeletePhoto();
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(obj.Photo));
        }

        // Get previous photo for admin log
        var channelReadModel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(channelId));
        IPhoto prevPhoto = channelReadModel?.PhotoId != null ? new TPhoto { Id = channelReadModel.PhotoId.Value, FileReference = [], Sizes = [] } : (IPhoto)new TPhotoEmpty();

        await Helpers.AdminLogHelper.LogChangePhoto(mongoDatabase, channelId, input.UserId, prevPhoto, photo);

        var command = new EditChannelPhotoCommand(ChannelId.Create(channelId), input.ToRequestInfo(), photoId, messageAction, randomHelper.NextInt64());
        await commandBus.PublishAsync(command);
        return null !;
    }
}