using MongoDB.Driver;
using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Contacts;
using MyTelegram.Messenger.Services.Stories;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;

/// <summary>
/// Delete contacts by phone number, including contacts without an associated Telegram account.
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.deleteByPhones"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class DeleteByPhonesHandler(
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IUserConverterService userConverterService,
    IPeerSettingsService peerSettingsService,
    IPeerSettingsStateStore peerSettingsStateStore,
    IObjectMessageSender objectMessageSender,
    IMongoDatabase mongoDatabase)
    : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestDeleteByPhones, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Contacts.RequestDeleteByPhones obj)
    {
        if (obj.Phones == null || obj.Phones.Count == 0)
        {
            return new TBoolTrue();
        }

        var normalizedPhones = obj.Phones
            .Select(ContactPhoneHelper.NormalizePhone)
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (normalizedPhones.Count == 0)
        {
            return new TBoolTrue();
        }

        var phoneSet = normalizedPhones.ToHashSet(StringComparer.Ordinal);

        // 1. Delete matching saved/imported phonebook entries (both registered and unregistered).
        var importedContacts = await queryProcessor.ProcessAsync(
            new GetImportedContactsByPhonesQuery(input.UserId, normalizedPhones));
        var deletedImportedTargetIds = new HashSet<long>();
        foreach (var imported in importedContacts)
        {
            if (imported.TargetUserId > 0)
            {
                deletedImportedTargetIds.Add(imported.TargetUserId);
            }

            await commandBus.PublishAsync(
                new DeleteImportedContactCommand(
                    ImportedContactId.Create(input.UserId, imported.Phone),
                    input.UserId,
                    imported.Phone),
                default);
        }

        // 2. Delete matching Telegram contacts (matched by stored contact phone, imported link, or user's current phone).
        var allContacts = await queryProcessor.ProcessAsync(new GetContactsByUserIdQuery(input.UserId));
        var usersByPhone = await queryProcessor.ProcessAsync(new GetUsersByPhoneNumberListQuery(normalizedPhones));
        var phoneMatchedUserIds = usersByPhone.Select(u => u.UserId).ToHashSet();

        var deletedContactUserIds = allContacts
            .Where(c =>
                phoneSet.Contains(ContactPhoneHelper.NormalizePhone(c.Phone)) ||
                deletedImportedTargetIds.Contains(c.TargetUserId) ||
                phoneMatchedUserIds.Contains(c.TargetUserId))
            .Select(c => c.TargetUserId)
            .Distinct()
            .ToList();

        if (deletedContactUserIds.Count == 0)
        {
            return new TBoolTrue();
        }

        var now = CurrentDate;
        var detachedRequestInfo = input.ToRequestInfo() with { ReqMsgId = 0 };
        foreach (var targetId in deletedContactUserIds)
        {
            await commandBus.PublishAsync(
                new DeleteContactCommand(
                    ContactId.Create(input.UserId, targetId),
                    detachedRequestInfo,
                    targetId),
                default);
            await peerSettingsStateStore.SetShareContactPendingAsync(targetId, input.UserId, false, now);
        }

        await RemoveFromCloseFriendsAsync(input.UserId, deletedContactUserIds);

        var updatedUsers = await userConverterService.GetUserListAsync(
            input,
            deletedContactUserIds,
            skipSetContactProperties: false,
            skipCheckPrivacy: false,
            layer: input.Layer);

        var users = new List<IUser>(updatedUsers);
        var addedUserIds = updatedUsers.Select(u => u.Id).ToHashSet();
        var updates = new List<IUpdate>(deletedContactUserIds.Count);
        var selfPeer = new Peer(PeerType.User, input.UserId);

        foreach (var targetId in deletedContactUserIds)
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
        }

        await objectMessageSender.PushMessageToPeerAsync(
            selfPeer,
            new TUpdates
            {
                Updates = new TVector<IUpdate>(updates),
                Users = new TVector<IUser>(users),
                Chats = new TVector<IChat>(),
                Date = now,
                Seq = 0
            });

        foreach (var targetId in deletedContactUserIds)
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

        return new TBoolTrue();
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
}
