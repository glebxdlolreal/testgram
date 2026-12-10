using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Contacts;
using MyTelegram.Messenger.Services.Privacy;
using MyTelegram.Messenger.Services.Profile;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;

/// <summary>
/// Add an existing telegram user as contact.Use <a href="https://corefork.telegram.org/method/contacts.importContacts">contacts.importContacts</a> to add contacts by phone number, without knowing their Telegram ID.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 CONTACT_ID_INVALID The provided contact ID is invalid.
/// 400 CONTACT_NAME_EMPTY Contact name empty.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.addContact"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class AddContactHandler(
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IAccessHashHelper2 accessHashHelper2,
    IFromMessagePeerResolver fromMessagePeerResolver,
    IUserAppService userAppService,
    IPrivacyService privacyService,
    IPeerSettingsStateStore peerSettingsStateStore,
    IPeerSettingsService peerSettingsService,
    IObjectMessageSender objectMessageSender,
    IAppConfigHelper? appConfigHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestAddContact, MyTelegram.Schema.IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestAddContact obj)
    {
        var peer = obj.Id.ToPeer(input.UserId);
        switch (obj.Id)
        {
            case TInputUser:
                await accessHashHelper2.CheckAccessHashAsync(input, obj.Id);
                break;
            case TInputUserFromMessage inputUserFromMessage:
                await fromMessagePeerResolver.ResolveUserIdAsync(
                    input,
                    inputUserFromMessage.Peer,
                    inputUserFromMessage.MsgId,
                    inputUserFromMessage.UserId);
                break;
            case TInputUserSelf:
            case TInputUserEmpty:
                RpcErrors.RpcErrors400.ContactIdInvalid.ThrowRpcError();
                break;
        }

        if (peer.PeerType != PeerType.User || peer.PeerId <= 0 || peer.PeerId == input.UserId)
        {
            RpcErrors.RpcErrors400.ContactIdInvalid.ThrowRpcError();
        }

        var firstName = ContactPhoneHelper.NormalizeName(obj.FirstName);
        var lastName = ContactPhoneHelper.NormalizeName(obj.LastName);
        if (string.IsNullOrEmpty(firstName) && string.IsNullOrEmpty(lastName))
        {
            RpcErrors.RpcErrors400.ContactNameEmpty.ThrowRpcError();
        }

        // Bots, system users, and deleted users cannot be added as contacts.
        var targetUser = await userAppService.GetAsync(peer.PeerId);
        if (targetUser == null || targetUser.IsDeleted == true || PeerKindHelper.IsBotOrSystem(targetUser))
        {
            RpcErrors.RpcErrors400.ContactIdInvalid.ThrowRpcError();
        }

        var existingContacts = await queryProcessor.ProcessAsync(
            new GetContactListBySelfIdAndTargetUserIdQuery(input.UserId, peer.PeerId));
        var existingMyContact = existingContacts?
            .FirstOrDefault(p => p.SelfUserId == input.UserId && p.TargetUserId == peer.PeerId);
        var existingTargetContact = existingContacts?
            .FirstOrDefault(p => p.SelfUserId == peer.PeerId && p.TargetUserId == input.UserId);

        // Honor add_phone_privacy_exception (requested when peerSettings.need_contacts_exception is true).
        if (obj.AddPhonePrivacyException)
        {
            var tlRules = await privacyService.AddUserAllowExceptionAsync(
                input.UserId, PrivacyType.PhoneNumber, peer.PeerId);
            var privacyUpdates = new TUpdates
            {
                Updates = new TVector<IUpdate>(new TUpdatePrivacy
                {
                    Key = new TPrivacyKeyPhoneNumber(),
                    Rules = new TVector<IPrivacyRule>(tlRules)
                }),
                Users = new TVector<IUser>(),
                Chats = new TVector<IChat>(),
                Date = CurrentDate,
                Seq = 0
            };
            await objectMessageSender.PushMessageToPeerAsync(
                new Peer(PeerType.User, input.UserId),
                privacyUpdates,
                excludeAuthKeyId: input.PermAuthKeyId);

            var selfUser = await userAppService.GetAsync(input.UserId);
            if (!string.IsNullOrEmpty(selfUser?.PhoneNumber))
            {
                if (existingTargetContact != null && string.IsNullOrEmpty(existingTargetContact.Phone))
                {
                    await commandBus.PublishAsync(
                        new UpdateContactPhoneCommand(
                            ContactId.Create(peer.PeerId, input.UserId),
                            peer.PeerId,
                            input.UserId,
                            selfUser.PhoneNumber),
                        default);
                }

                await objectMessageSender.PushMessageToPeerAsync(
                    new Peer(PeerType.User, peer.PeerId),
                    new TUpdateShort
                    {
                        Update = new TUpdateUserPhone { UserId = input.UserId, Phone = selfUser.PhoneNumber },
                        Date = CurrentDate
                    });
            }
        }

        // Editing an existing contact often omits phone (e.g. iOS UpdateContactName sends phone: "");
        // preserve the previously stored phone and never re-trigger the share_contact action bar on edit.
        var normalizedPhone = ContactPhoneHelper.NormalizePhone(obj.Phone);
        var effectivePhone = !string.IsNullOrEmpty(normalizedPhone)
            ? normalizedPhone
            : (existingMyContact?.Phone ?? string.Empty);

        // Per https://corefork.telegram.org/api/action-bar#share-phone-number:
        // Adding a NEW contact WITHOUT a phone number activates the share_contact action bar for the
        // other user whenever they have not already exposed their phone to us.
        if (existingMyContact == null &&
            string.IsNullOrEmpty(effectivePhone) &&
            !await peerSettingsService.IsPhoneVisibleToAsync(peer.PeerId, input.UserId))
        {
            await peerSettingsStateStore.SetShareContactPendingAsync(peer.PeerId, input.UserId, true, CurrentDate);
        }

        var updateNote = obj.Note != null;
        var (noteText, noteEntities) = updateNote ? ContactNoteHelper.Normalize(obj.Note, appConfigHelper) : (null, null);

        var command = new AddContactCommand(
            ContactId.Create(input.UserId, peer.PeerId),
            input.ToRequestInfo(),
            input.UserId,
            peer.PeerId,
            effectivePhone,
            firstName,
            lastName,
            obj.AddPhonePrivacyException,
            updateNote,
            noteText,
            noteEntities);
        await commandBus.PublishAsync(command, default);

        return null!;
    }
}
