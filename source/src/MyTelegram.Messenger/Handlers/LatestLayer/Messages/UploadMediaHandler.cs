using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.Dice;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Upload a file and associate it to a chat (without actually sending it to the chat)May also be used in a <a href="https://corefork.telegram.org/api/bots/connected-business-bots">business connection</a>, <em>not</em> by wrapping the query in <a href="https://corefork.telegram.org/method/invokeWithBusinessConnection">invokeWithBusinessConnection »</a>, but rather by specifying the business connection ID in the <code>business_connection_id</code> parameter.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 CHAT_RESTRICTED You can't send messages in this chat, you were restricted.
/// 403 CHAT_WRITE_FORBIDDEN You can't write in this chat.
/// 400 FILE_PARTS_INVALID The number of file parts is invalid.
/// 400 FILE_PART_LENGTH_INVALID The length of a file part is invalid.
/// 400 IMAGE_PROCESS_FAILED Failure while processing image.
/// 400 INPUT_USER_DEACTIVATED The specified user was deleted.
/// 400 MEDIA_INVALID Media invalid.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 PHOTO_EXT_INVALID The extension of the photo is invalid.
/// 400 PHOTO_INVALID_DIMENSIONS The photo dimensions are invalid.
/// 400 PHOTO_SAVE_FILE_INVALID Internal issues, try again later.
/// 400 USER_BANNED_IN_CHANNEL You're banned from sending messages in supergroups/channels.
/// 400 VOICE_MESSAGES_FORBIDDEN This user's privacy settings forbid you from sending voice messages.
/// 400 WEBPAGE_CURL_FAILED Failure while fetching the webpage with cURL.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.uploadMedia"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class UploadMediaHandler(
    IMediaHelper mediaHelper,
    MyTelegram.Messenger.Services.Stickers.IAttachedStickerRecorder attachedStickerRecorder, IPremiumLimitGuard premiumLimitGuard)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestUploadMedia, MyTelegram.Schema.IMessageMedia>
{
    protected override async Task<IMessageMedia> HandleCoreAsync(IRequestInput input, RequestUploadMedia obj)
    {
        // There is nothing to pre-upload for a dice or paid media wrapper: paid media items are
        // pre-uploaded individually as photos/videos and then wrapped in inputMediaPaidMedia on sendMedia.
        DiceMediaGuard.ThrowIfDice(obj.Media);
        if (obj.Media is TInputMediaPaidMedia)
        {
            RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();
        }

        // upload_max_fileparts_default / _premium: 2 GB, or 4 GB with Premium.
        // See https://corefork.telegram.org/api/premium#doubled-limits
        await premiumLimitGuard.EnsureUploadPartsAsync(input.UserId, obj.Media);
        var media = await mediaHelper.SaveMediaAsync(obj.Media, input.UserId);
        if (media == null)
        {
            RpcErrors.RpcErrors400.MediaInvalid.ThrowRpcError();
        }

        // This method is how a client pre-uploads media it will send later, so the attached stickersets have
        // to be recorded here too — the send call that follows references the media by id and no longer
        // carries the sticker list.
        return (await attachedStickerRecorder.ProcessAsync(obj.Media, media))!;
    }
}