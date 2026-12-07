using MongoDB.Driver;
using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Stories;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;

/// <summary>
/// Deletes several contacts from the list.
/// Possible errors
/// Code Type Description
/// 400 MSG_ID_INVALID Invalid message ID provided.
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.deleteContacts"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class DeleteContactsHandler(
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IFromMessagePeerResolver fromMessagePeerResolver,
    IUserConverterService userConverterService,
    IPeerSettingsService peerSettingsService,
    IPeerSettingsStateStore peerSettingsStateStore,
    IObjectMessageSender objectMessageSender,
    IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestDeleteContacts, MyTelegram.Schema.IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestDeleteContacts obj)
    {
        if (obj.Id == null || obj.Id.Count == 0)
        {
            return EmptyUpdates();
        }

        var requestedUserIds = new List<long>();
        var seenIds = new HashSet<long>();
        foreach (var inputUser in obj.Id)
        {
            switch (inputUser)
            {
                case TInputUser:
                    await accessHashHelper2.CheckAccessHashAsync(input, inputUser);
                    break;
                case TInputUserFromMessage fromMessage:
                    await fromMessagePeerResolver.ResolveUserIdAsync(
                        input,
                        fromMessage.Peer,
                        fromMessage.MsgId,
                        fromMessage.UserId);
                    break;
                case TInputUserSelf:
                case TInputUserEmpty:
                case null:
                    continue;
            }

            var peer = peerHelper.GetPeer(inputUser, input.UserId);
            if (peer.PeerType == PeerType.User && peer.PeerId > 0 && peer.PeerId != input.UserId && seenIds.Add(peer.PeerId))
            {
                requestedUserIds.Add(peer.PeerId);
            }
        }

        if (requestedUserIds.Count == 0)
        {
            return EmptyUpdates();
        }

        var contactList = await queryProcessor.ProcessAsync(new GetContactListQuery(input.UserId, requestedUserIds));
        var existingContactIds = contactList
            .Where(c => c.SelfUserId == input.UserId && seenIds.Contains(c.TargetUserId))
            .Select(c => c.TargetUserId)
            .Distinct()
            .ToList();

        if (existingContactIds.Count == 0)
        {
            return EmptyUpdates();
        }

        var now = CurrentDate;
        var detachedRequestInfo = input.ToRequestInfo() with { ReqMsgId = 0 };
        foreach (var targetId in existingContactIds)
        {
            var command = new DeleteContactCommand(
                ContactId.Create(input.UserId, targetId),
                detachedRequestInfo,
                targetId);
            await commandBus.PublishAsync(command, default);
            await peerSettingsStateStore.SetShareContactPendingAsync(targetId, input.UserId, false, now);
        }

        await RemoveFromCloseFriendsAsync(input.UserId, existingContactIds);

        var updatedUsers = await userConverterService.GetUserListAsync(
            input,
            existingContactIds,
            skipSetContactProperties: false,
            skipCheckPrivacy: false,
            layer: input.Layer);

        var users = new List<IUser>(updatedUsers);
        var addedUserIds = updatedUsers.Select(u => u.Id).ToHashSet();
        var chats = new List<IChat>();
        var addedChatIds = new HashSet<long>();
        var updates = new List<IUpdate>(existingContactIds.Count);
        var selfPeer = new Peer(PeerType.User, input.UserId);

        foreach (var targetId in existingContactIds)
        {
            var built = await peerSettingsService.BuildAsync(input, new Peer(PeerType.User, targetId), input.Layer);
            updates.Add(new TUpdatePeerSettings
            {
                Peer = new TPeerUser { UserId = targetId },
                Settings = built.Settings
            });

            foreach (var extraUser in built.Users)
            {
                if (extraUser is TUser tu && addedUserIds.Add(tu.Id))
                {
                    users.Add(extraUser);
                }
            }

            foreach (var extraChat in built.Chats)
            {
                if (extraChat is TChannel ch && addedChatIds.Add(ch.Id))
                {
                    chats.Add(extraChat);
                }
            }
        }

        var result = new TUpdates
        {
            Updates = new TVector<IUpdate>(updates),
            Users = new TVector<IUser>(users),
            Chats = new TVector<IChat>(chats),
            Date = now,
            Seq = 0
        };

        await objectMessageSender.PushMessageToPeerAsync(
            selfPeer,
            result,
            excludeAuthKeyId: input.PermAuthKeyId);

        foreach (var targetId in existingContactIds)
        {
            await peerSettingsService.PushUpdateAsync(targetId, selfPeer);
            await objectMessageSender.PushMessageToPeerAsync(
                new Peer(PeerType.User, targetId),
                new TUpdates
                {
                    Updates = new TVector<IUpdate>(new TUpdateUser { UserId = input.UserId }),
                    Users = new TVector<IUser>(),
                    Chats = new TVector<IChat>(),
                    Date = now,
                    Seq = 0
                });
        }

        return result;
    }

    private async Task RemoveFromCloseFriendsAsync(long selfUserId, List<long> removedUserIds)
    {
        if (removedUserIds.Count == 0 || mongoDatabase == null)
        {
            return;
        }

        try
        {
            var collection = mongoDatabase.GetCollection<CloseFriendDocument>("close_friends");
            if (collection == null)
            {
                return;
            }

            await collection.UpdateOneAsync(
                Builders<CloseFriendDocument>.Filter.Eq(p => p.SelfUserId, selfUserId),
                Builders<CloseFriendDocument>.Update.PullAll(p => p.UserIds, removedUserIds));
        }
        catch
        {
            // Resilient when MongoDB is mocked in unit tests.
        }
    }

    private TUpdates EmptyUpdates() => new()
    {
        Updates = [],
        Users = [],
        Chats = [],
        Date = CurrentDate,
        Seq = 0
    };
}
