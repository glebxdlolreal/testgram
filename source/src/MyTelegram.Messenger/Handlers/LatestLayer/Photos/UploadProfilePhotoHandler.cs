using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Photos;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Photos;

/// <summary>
/// Updates current user profile photo (or a bot owned by the current user).
/// The <code>file</code>, <code>video</code> and <code>video_emoji_markup</code> flags are mutually exclusive.
/// Possible errors
/// Code Type Description
/// 400 ALBUM_PHOTOS_TOO_MANY You have uploaded too many profile photos, delete some before retrying.
/// 400 BOT_FALLBACK_UNSUPPORTED The fallback flag can't be set for bots.
/// 400 BOT_INVALID This is not a valid bot.
/// 400 EMOJI_MARKUP_INVALID The specified <code>video_emoji_markup</code> was invalid.
/// 400 FILE_PARTS_INVALID The number of file parts is invalid.
/// 400 IMAGE_PROCESS_FAILED Failure while processing image.
/// 400 PHOTO_CROP_FILE_MISSING Photo crop file missing.
/// 400 PHOTO_CROP_SIZE_SMALL Photo is too small.
/// 400 PHOTO_EXT_INVALID The extension of the photo is invalid.
/// 400 PHOTO_FILE_MISSING Profile photo file missing.
/// 400 PHOTO_INVALID Photo invalid.
/// 400 STICKER_MIME_INVALID The specified sticker MIME type is invalid.
/// 400 VIDEO_FILE_INVALID The specified video file is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/photos.uploadProfilePhoto"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class UploadProfilePhotoHandler(
    IMediaHelper mediaHelper,
    ICommandBus commandBus,
    IAccessHashHelper2 accessHashHelper,
    IPeerHelper peerHelper,
    IUserAppService userAppService,
    IMongoDatabase mongoDatabase,
    IVideoAvatarService? videoAvatarService = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Photos.RequestUploadProfilePhoto, MyTelegram.Schema.Photos.IPhoto>
{
    protected override async Task<MyTelegram.Schema.Photos.IPhoto> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Photos.RequestUploadProfilePhoto obj)
    {
        var targetUserId = input.UserId;
        if (obj.Bot != null)
        {
            if (obj.Fallback)
            {
                RpcErrors.RpcErrors400.BotFallbackUnsupported.ThrowRpcError();
            }

            targetUserId = await ResolveOwnedBotUserIdAsync(
                input, obj.Bot, accessHashHelper, peerHelper, userAppService, mongoDatabase);
        }

        if (obj.File == null && obj.Video == null && obj.VideoEmojiMarkup == null)
        {
            RpcErrors.RpcErrors400.PhotoFileMissing.ThrowRpcError();
        }

        SavePhotoResult r;
        if (videoAvatarService != null)
        {
            r = await videoAvatarService.SaveProfilePhotoAsync(new SaveProfilePhotoInput(
                input.ReqMsgId,
                input.UserId,
                targetUserId,
                obj.File,
                obj.Video,
                obj.VideoStartTs,
                obj.VideoEmojiMarkup,
                IsProfilePhoto: !obj.Fallback));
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
                    parts = inputFileBig.Parts;
                    name = inputFileBig.Name;
                    break;
            }

            var fileId = file?.GetFileId() ?? 0L;
            r = await mediaHelper.SavePhotoAsync(
                input.ReqMsgId,
                input.UserId,
                fileId,
                obj.Video != null,
                obj.VideoStartTs,
                parts,
                name,
                md5 ?? string.Empty,
                obj.VideoEmojiMarkup,
                isProfilePhoto: !obj.Fallback,
                photoOwnerUserId: targetUserId);
        }

        var command = new UploadProfilePhotoCommand(UserId.Create(targetUserId), input.ToRequestInfo(), r.PhotoId, obj.Fallback, obj.VideoEmojiMarkup);
        await commandBus.PublishAsync(command);
        return null!;
    }

    internal static async Task<long> ResolveOwnedBotUserIdAsync(
        IRequestInput input,
        IInputUser inputBot,
        IAccessHashHelper2 accessHashHelper,
        IPeerHelper peerHelper,
        IUserAppService userAppService,
        IMongoDatabase mongoDatabase)
    {
        if (inputBot is TInputUserEmpty or TInputUserSelf)
        {
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        }

        await accessHashHelper.CheckAccessHashAsync(input, inputBot);
        var botPeer = peerHelper.GetPeer(inputBot, input.UserId);
        var botUser = await userAppService.GetAsync(botPeer.PeerId);
        if (botUser == null || !botUser.Bot || botUser.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        }

        var isOwner = await mongoDatabase.GetCollection<BsonDocument>("bot-owners")
            .Find(Builders<BsonDocument>.Filter.Eq("BotId", botPeer.PeerId) &
                  Builders<BsonDocument>.Filter.Eq("OwnerId", input.UserId))
            .Limit(1)
            .AnyAsync();

        if (!isOwner)
        {
            var botDoc = await mongoDatabase.GetCollection<BsonDocument>("eventflow-userreadmodel")
                .Find(Builders<BsonDocument>.Filter.Eq("UserId", botPeer.PeerId))
                .FirstOrDefaultAsync();
            if (botDoc != null && botDoc.TryGetValue("CreatorUserId", out var creator) && !creator.IsBsonNull)
            {
                isOwner = creator.ToInt64() == input.UserId;
            }
        }

        if (!isOwner)
        {
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        }

        return botPeer.PeerId;
    }
}
