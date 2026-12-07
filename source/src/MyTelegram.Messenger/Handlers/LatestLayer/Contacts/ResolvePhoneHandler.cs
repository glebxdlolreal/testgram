using MyTelegram.Messenger.Services.Contacts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;

/// <summary>
/// Resolve a phone number to get user info, if their privacy settings allow it.
/// Possible errors
/// Code Type Description
/// 400 PHONE_NOT_OCCUPIED No user is associated to the specified phone number.
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.resolvePhone"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ResolvePhoneHandler(
    IQueryProcessor queryProcessor,
    IPrivacyAppService privacyAppService,
    IUserConverterService userConverterService)
    : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestResolvePhone, MyTelegram.Schema.Contacts.IResolvedPeer>
{
    protected override async Task<MyTelegram.Schema.Contacts.IResolvedPeer> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Contacts.RequestResolvePhone obj)
    {
        var phone = ContactPhoneHelper.NormalizePhone(obj.Phone);
        if (string.IsNullOrEmpty(phone))
        {
            RpcErrors.RpcErrors400.PhoneNotOccupied.ThrowRpcError();
        }

        var userReadModel = await queryProcessor.ProcessAsync(new GetUserByPhoneNumberQuery(phone));
        if (userReadModel == null ||
            userReadModel.IsDeleted == true ||
            userReadModel.Bot ||
            PeerKindHelper.IsSystemUserId(userReadModel.UserId))
        {
            RpcErrors.RpcErrors400.PhoneNotOccupied.ThrowRpcError();
        }

        if (userReadModel!.UserId != input.UserId)
        {
            await privacyAppService.ApplyPrivacyAsync(input.UserId, userReadModel.UserId, _ =>
            {
                RpcErrors.RpcErrors400.PhoneNotOccupied.ThrowRpcError();
            }, [PrivacyType.AddedByPhone]);
        }

        var user = await userConverterService.GetUserAsync(
            input,
            userReadModel.UserId,
            skipSetContactProperties: false,
            skipPrivacy: false,
            layer: input.Layer);

        return new TResolvedPeer
        {
            Chats = new TVector<IChat>(),
            Peer = new TPeerUser
            {
                UserId = userReadModel.UserId
            },
            Users = new TVector<IUser>(user)
        };
    }
}
