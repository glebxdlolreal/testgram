using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Privacy;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;

/// <summary>
/// If the <a href="https://corefork.telegram.org/api/action-bar#share-phone-number">share phone number action bar is active</a>, share our phone number with that user (and add them as contact if not already one).
/// Possible errors
/// Code Type Description
/// 400 CONTACT_ADD_MISSING Contact to add is missing.
/// 400 CONTACT_ID_INVALID The provided contact ID is invalid.
/// 400 CONTACT_REQ_MISSING Missing contact request.
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.acceptContact"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class AcceptContactHandler(
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IAccessHashHelper2 accessHashHelper2,
    IUserAppService userAppService,
    IUserConverterService userConverterService,
    IPeerHelper peerHelper,
    IPrivacyService privacyService,
    IPeerSettingsStateStore peerSettingsStateStore,
    IPeerSettingsService peerSettingsService,
    IObjectMessageSender objectMessageSender,
    IFromMessagePeerResolver? fromMessagePeerResolver = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestAcceptContact, MyTelegram.Schema.IUpdates>
{
    protected override async Task<MyTelegram.Schema.IUpdates> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Contacts.RequestAcceptContact obj)
    {
        if (obj.Id is null or TInputUserEmpty or TInputUserSelf)
        {
            RpcErrors.RpcErrors400.ContactIdInvalid.ThrowRpcError();
        }

        switch (obj.Id)
        {
            case TInputUser:
                await accessHashHelper2.CheckAccessHashAsync(input, obj.Id);
                break;
            case TInputUserFromMessage inputUserFromMessage when fromMessagePeerResolver != null:
                await fromMessagePeerResolver.ResolveUserIdAsync(
                    input,
                    inputUserFromMessage.Peer,
                    inputUserFromMessage.MsgId,
                    inputUserFromMessage.UserId);
                break;
        }

        var peer = peerHelper.GetPeer(obj.Id!, input.UserId);
        if (peer == null || peer.PeerType != PeerType.User || peer.PeerId <= 0 || peer.PeerId == input.UserId)
        {
            RpcErrors.RpcErrors400.ContactIdInvalid.ThrowRpcError();
        }

        var targetUser = await userAppService.GetAsync(peer!.PeerId);
        if (targetUser == null || targetUser.IsDeleted == true || targetUser.Bot ||
            PeerKindHelper.IsSystemUserId(peer.PeerId))
        {
            RpcErrors.RpcErrors400.ContactIdInvalid.ThrowRpcError();
        }

        var contacts = await queryProcessor.ProcessAsync(
            new GetContactListBySelfIdAndTargetUserIdQuery(input.UserId, peer.PeerId));
        var myContact = contacts?.FirstOrDefault(p => p.SelfUserId == input.UserId && p.TargetUserId == peer.PeerId);
        var targetContact = contacts?.FirstOrDefault(p => p.SelfUserId == peer.PeerId && p.TargetUserId == input.UserId);
        var state = await peerSettingsStateStore.GetAsync(input.UserId, peer);

        var hasPendingRequest = state?.ShareContactPending == true ||
                                (targetContact != null &&
                                 string.IsNullOrEmpty(targetContact.Phone) &&
                                 state?.ShareContactDismissed != true);
        if (!hasPendingRequest)
        {
            RpcErrors.RpcErrors400.ContactReqMissing.ThrowRpcError();
        }

        var selfUser = await userAppService.GetAsync(input.UserId);
        if (string.IsNullOrEmpty(selfUser?.PhoneNumber))
        {
            RpcErrors.RpcErrors400.ContactAddMissing.ThrowRpcError();
        }

        // Share caller's phone number with the requesting user via an explicit phone privacy exception.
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

        await peerSettingsStateStore.MarkShareContactAcceptedAsync(input.UserId, peer.PeerId, CurrentDate);

        // Per https://corefork.telegram.org/api/contacts#adding-telegram-users-as-contacts:
        // "if they accept, their phone number will be automatically added to our contact."
        if (targetContact != null && string.IsNullOrEmpty(targetContact.Phone))
        {
            await commandBus.PublishAsync(
                new UpdateContactPhoneCommand(
                    ContactId.Create(peer.PeerId, input.UserId),
                    peer.PeerId,
                    input.UserId,
                    selfUser!.PhoneNumber),
                default);
        }

        // Notify the requesting user that our phone number is now visible to them.
        await objectMessageSender.PushMessageToPeerAsync(
            new Peer(PeerType.User, peer.PeerId),
            new TUpdateShort
            {
                Update = new TUpdateUserPhone { UserId = input.UserId, Phone = selfUser!.PhoneNumber },
                Date = CurrentDate
            });

        // If caller does not yet have target in contacts, add them (preserving phone privacy of target).
        if (myContact == null)
        {
            var canSeeTargetPhone = await peerSettingsService.IsPhoneVisibleToAsync(peer.PeerId, input.UserId);
            var command = new AddContactCommand(
                ContactId.Create(input.UserId, peer.PeerId),
                input.ToRequestInfo(),
                input.UserId,
                peer.PeerId,
                canSeeTargetPhone ? targetUser!.PhoneNumber : string.Empty,
                targetUser!.FirstName,
                targetUser.LastName,
                addPhonePrivacyException: true);
            await commandBus.PublishAsync(command, default);
            return null!;
        }

        // Target is already in caller's contacts: keep their contact name intact and return updated peerSettings.
        var built = await peerSettingsService.BuildAsync(input, peer, input.Layer);
        var targetTlUser = await userConverterService.GetUserAsync(
            input, peer.PeerId, skipSetContactProperties: false, skipPrivacy: false, layer: input.Layer);

        var users = new List<IUser> { targetTlUser };
        foreach (var extra in built.Users)
        {
            if (extra is TUser tu && tu.Id != peer.PeerId)
            {
                users.Add(extra);
            }
        }

        var result = new TUpdates
        {
            Chats = new TVector<IChat>(built.Chats),
            Date = CurrentDate,
            Seq = 0,
            Updates = new TVector<IUpdate>(new TUpdatePeerSettings
            {
                Peer = new TPeerUser { UserId = peer.PeerId },
                Settings = built.Settings
            }),
            Users = new TVector<IUser>(users)
        };

        await peerSettingsService.PushUpdateAsync(input.UserId, peer, excludeAuthKeyId: input.PermAuthKeyId, layer: input.Layer);
        await peerSettingsService.PushUpdateAsync(peer.PeerId, new Peer(PeerType.User, input.UserId));
        return result;
    }
}
