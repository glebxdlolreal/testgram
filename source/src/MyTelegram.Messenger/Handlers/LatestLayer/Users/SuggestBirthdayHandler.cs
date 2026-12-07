using MyTelegram.Messenger.Services.Profile;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Users;

/// <summary>
/// Suggest a birthday to a user.
/// Possible errors
/// Code Type Description
/// 400 BIRTHDAY_ALREADY The specified user already has a visible birthday set.
/// 400 BIRTHDAY_INVALID An invalid birthday date/age was specified.
/// 400 USER_ID_INVALID The provided user ID is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/users.suggestBirthday"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SuggestBirthdayHandler(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper,
    IFromMessagePeerResolver fromMessagePeerResolver,
    IUserAppService userAppService,
    IPrivacyAppService privacyAppService,
    IMessageAppService messageAppService)
    : RpcResultObjectHandler<MyTelegram.Schema.Users.RequestSuggestBirthday, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Users.RequestSuggestBirthday obj)
    {
        switch (obj.Id)
        {
            case TInputUser:
                await accessHashHelper.CheckAccessHashAsync(input, obj.Id);
                break;
            case TInputUserFromMessage fromMsg:
                await fromMessagePeerResolver.ResolveUserIdAsync(input, fromMsg.Peer, fromMsg.MsgId, fromMsg.UserId);
                break;
            default:
                RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
                return null!;
        }

        var targetPeer = peerHelper.GetPeer(obj.Id, input.UserId);
        var targetUserId = targetPeer.PeerId;
        if (targetUserId <= 0 || targetUserId == input.UserId)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        var userReadModel = await userAppService.GetAsync(targetUserId);
        if (PeerKindHelper.IsBotOrSystem(userReadModel) || userReadModel!.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        if (obj.Birthday == null || !BirthdayHelper.IsValid(obj.Birthday.Day, obj.Birthday.Month, obj.Birthday.Year))
        {
            RpcErrors.RpcErrors400.BirthdayInvalid.ThrowRpcError();
        }

        // Per https://corefork.telegram.org/api/profile#birthday:
        // Suggesting is allowed when the target has no birthday OR their birthday is hidden from us by privacy;
        // if they already have a birthday visible to us, return 400 BIRTHDAY_ALREADY.
        if (userReadModel!.Birthday != null)
        {
            var birthdayVisible = true;
            await privacyAppService.ApplyPrivacyAsync(
                input.UserId,
                targetUserId,
                _ => birthdayVisible = false,
                [PrivacyType.Birthday]);

            if (birthdayVisible)
            {
                ProfileRpcErrors.BirthdayAlready.ThrowRpcError();
            }
        }

        var action = new TMessageActionSuggestBirthday
        {
            Birthday = obj.Birthday!
        };

        var toPeer = new Peer(PeerType.User, targetUserId);
        var sendInput = new SendMessageInput(
            input.ToRequestInfo(),
            input.UserId,
            toPeer,
            string.Empty,
            Random.Shared.NextInt64(),
            sendMessageType: SendMessageType.MessageService,
            messageType: MessageType.Text,
            messageAction: action
        );

        await messageAppService.SendMessageAsync([sendInput]);
        return null!;
    }
}
