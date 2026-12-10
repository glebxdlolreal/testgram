using MyTelegram.Messenger.Services.Profile;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;

/// <summary>
/// Updates the private note of an existing contact.
/// Possible errors
/// Code Type Description
/// 400 CONTACT_ID_INVALID The provided contact ID is invalid.
/// 400 CONTACT_MISSING The specified user is not a contact.
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.updateContactNote"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class UpdateContactNoteHandler(
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IAccessHashHelper2 accessHashHelper2,
    IFromMessagePeerResolver fromMessagePeerResolver,
    IUserAppService userAppService,
    IAppConfigHelper? appConfigHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestUpdateContactNote, IBool>, IObjectHandler
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Contacts.RequestUpdateContactNote obj)
    {
        long targetUserId;
        switch (obj.Id)
        {
            case TInputUser inputUser:
                await accessHashHelper2.CheckAccessHashAsync(input, inputUser);
                targetUserId = inputUser.UserId;
                break;
            case TInputUserFromMessage inputUserFromMessage:
                await fromMessagePeerResolver.ResolveUserIdAsync(input, inputUserFromMessage.Peer,
                    inputUserFromMessage.MsgId, inputUserFromMessage.UserId);
                targetUserId = inputUserFromMessage.UserId;
                break;
            default:
                RpcErrors.RpcErrors400.ContactIdInvalid.ThrowRpcError();
                return null!;
        }

        if (targetUserId <= 0 || targetUserId == input.UserId)
        {
            RpcErrors.RpcErrors400.ContactIdInvalid.ThrowRpcError();
        }

        var targetUser = await userAppService.GetAsync(targetUserId);
        if (PeerKindHelper.IsBotOrSystem(targetUser) || targetUser!.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.ContactIdInvalid.ThrowRpcError();
        }

        var existingContact = await queryProcessor.ProcessAsync(new GetContactQuery(input.UserId, targetUserId));
        if (existingContact == null)
        {
            RpcErrors.RpcErrors400.ContactMissing.ThrowRpcError();
        }

        var (noteText, noteEntities) = ContactNoteHelper.Normalize(obj.Note, appConfigHelper);
        var command = new UpdateContactNoteCommand(
            ContactId.Create(input.UserId, targetUserId),
            input.ToRequestInfo(),
            input.UserId,
            targetUserId,
            noteText,
            noteEntities);
        await commandBus.PublishAsync(command);

        return null!;
    }
}
