using MyTelegram.Messenger.Services.ActionBar;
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
    IUserAppService userAppService,
    IPrivacyService privacyService,
    IPeerSettingsStateStore peerSettingsStateStore,
    IPeerSettingsService peerSettingsService,
    IObjectMessageSender objectMessageSender)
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
                await ValidateSourceMessageAsync(input, inputUserFromMessage.Peer, inputUserFromMessage.MsgId);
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

        if (string.IsNullOrWhiteSpace(obj.FirstName) && string.IsNullOrWhiteSpace(obj.LastName))
        {
            RpcErrors.RpcErrors400.ContactNameEmpty.ThrowRpcError();
        }

        // Bots and system users cannot be added as contacts (would otherwise let users
        // give bots a custom display name, which is not allowed by Telegram).
        if (await PeerKindHelper.IsBotOrSystemAsync(queryProcessor, peer.PeerId))
        {
            RpcErrors.RpcErrors400.ContactIdInvalid.ThrowRpcError();
        }

        var targetUser = await userAppService.GetAsync(peer.PeerId);
        if (targetUser == null || targetUser.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.ContactIdInvalid.ThrowRpcError();
        }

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
                await objectMessageSender.PushMessageToPeerAsync(
                    new Peer(PeerType.User, peer.PeerId),
                    new TUpdateShort
                    {
                        Update = new TUpdateUserPhone { UserId = input.UserId, Phone = selfUser.PhoneNumber },
                        Date = CurrentDate
                    });
            }
        }

        // Per https://corefork.telegram.org/api/action-bar#share-phone-number:
        // Adding a user WITHOUT a phone number activates the share_contact action bar for the other
        // user whenever they have not already exposed their phone to us (and have no higher-priority bar).
        var addedWithoutPhone = string.IsNullOrWhiteSpace(obj.Phone);
        if (addedWithoutPhone && !await peerSettingsService.IsPhoneVisibleToAsync(peer.PeerId, input.UserId))
        {
            await peerSettingsStateStore.SetShareContactPendingAsync(peer.PeerId, input.UserId, true, CurrentDate);
        }

        var updateNote = obj.Note != null;
        var (noteText, noteEntities) = updateNote ? ContactNoteHelper.Normalize(obj.Note) : (null, null);

        var command = new AddContactCommand(
            ContactId.Create(input.UserId, peer.PeerId),
            input.ToRequestInfo(),
            input.UserId,
            peer.PeerId,
            obj.Phone ?? string.Empty,
            obj.FirstName,
            obj.LastName,
            obj.AddPhonePrivacyException,
            updateNote,
            noteText,
            noteEntities);
        await commandBus.PublishAsync(command, default);

        return null!;
    }

    private async Task ValidateSourceMessageAsync(IRequestInput input, IInputPeer peer, int messageId)
    {
        var ownerPeerId = GetOwnerPeerId(input, peer);
        if (ownerPeerId == null)
        {
            RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
            return;
        }

        var messageReadModel = await queryProcessor.ProcessAsync(new GetMessageByIdQuery(MessageId.Create(ownerPeerId.Value, messageId).Value));
        if (messageReadModel == null)
        {
            RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
        }
    }

    private static long? GetOwnerPeerId(IRequestInput input, IInputPeer peer) =>
        peer switch
        {
            TInputPeerChannel inputPeerChannel => inputPeerChannel.ChannelId,
            TInputPeerChat inputPeerChat => inputPeerChat.ChatId,
            TInputPeerUser or TInputPeerSelf => input.UserId,
            _ => null,
        };
}
