using MyTelegram.Messenger.Services.ActionBar;
using MyTelegram.Messenger.Services.Contacts;
using MyTelegram.Messenger.Services.Profile;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;

/// <summary>
/// Imports contacts: saves a full list on the server, adds already registered contacts to the contact list, returns added contacts and their info.
/// Use <a href="https://corefork.telegram.org/method/contacts.addContact">contacts.addContact</a> to add Telegram contacts without actually using their phone number.
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.importContacts"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ImportContactsHandler(
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IPrivacyAppService privacyAppService,
    IUserConverterService userConverterService,
    IPeerSettingsService peerSettingsService,
    IObjectMessageSender objectMessageSender,
    IAppConfigHelper? appConfigHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestImportContacts, MyTelegram.Schema.Contacts.IImportedContacts>
{
    public const int MaxContactsPerBatch = 1000;

    protected override async Task<IImportedContacts> HandleCoreAsync(IRequestInput input, RequestImportContacts obj)
    {
        if (obj.Contacts == null || obj.Contacts.Count == 0)
        {
            return EmptyResult();
        }

        var batch = obj.Contacts.Take(MaxContactsPerBatch).ToList();
        var retryContacts = obj.Contacts.Count > MaxContactsPerBatch
            ? obj.Contacts.Skip(MaxContactsPerBatch).Select(c => c.ClientId).ToList()
            : [];

        var normalizedPhones = batch
            .Select(c => ContactPhoneHelper.NormalizePhone(c.Phone))
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var usersByPhone = new Dictionary<string, IUserReadModel>(StringComparer.Ordinal);
        if (normalizedPhones.Count > 0)
        {
            var matchedUsers = await queryProcessor.ProcessAsync(new GetUsersByPhoneNumberListQuery(normalizedPhones));
            foreach (var user in matchedUsers)
            {
                if (user.IsDeleted == true || user.Bot || PeerKindHelper.IsSystemUserId(user.UserId))
                {
                    continue;
                }

                var key = ContactPhoneHelper.NormalizePhone(user.PhoneNumber);
                if (!string.IsNullOrEmpty(key) && !usersByPhone.ContainsKey(key))
                {
                    usersByPhone[key] = user;
                }
            }
        }

        // Honour privacyKeyAddedByPhone: users who disallow being found by phone stay unresolved
        // (userId 0) and are NOT reported in popular_invites so their existence is not leaked.
        var candidateUserIds = usersByPhone.Values
            .Select(u => u.UserId)
            .Where(id => id > 0 && id != input.UserId)
            .Distinct()
            .ToList();

        var restrictedUserIds = new HashSet<long>();
        if (candidateUserIds.Count > 0)
        {
            await privacyAppService.ApplyPrivacyListAsync(
                input.UserId,
                candidateUserIds,
                (_, restrictedUserId) => restrictedUserIds.Add(restrictedUserId),
                [PrivacyType.AddedByPhone]);
        }

        var now = CurrentDate;
        var importedList = new List<IImportedContact>();
        var importedUserIds = new List<long>();
        var unresolvedForPopularInvites = new List<(long ClientId, string Phone)>();
        var savedPhonesInBatch = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in batch)
        {
            var phone = ContactPhoneHelper.NormalizePhone(item.Phone);
            if (string.IsNullOrEmpty(phone))
            {
                continue;
            }

            usersByPhone.TryGetValue(phone, out var matchedUser);
            if (matchedUser?.UserId == input.UserId)
            {
                continue;
            }

            var hasRegisteredAccount = matchedUser != null;
            var userId = matchedUser != null && !restrictedUserIds.Contains(matchedUser.UserId)
                ? matchedUser.UserId
                : 0L;

            var firstName = ContactPhoneHelper.NormalizeName(item.FirstName);
            var lastName = ContactPhoneHelper.NormalizeName(item.LastName);
            if (string.IsNullOrEmpty(firstName) && string.IsNullOrEmpty(lastName))
            {
                firstName = phone;
            }

            var inputNote = item.Note;
            var updateNote = inputNote != null;
            var (noteText, noteEntities) = updateNote ? ContactNoteHelper.Normalize(inputNote, appConfigHelper) : (null, null);

            if (savedPhonesInBatch.Add(phone))
            {
                var phoneContact = new PhoneContact(
                    userId,
                    phone,
                    firstName,
                    lastName,
                    item.ClientId,
                    updateNote,
                    noteText,
                    noteEntities,
                    now);

                await commandBus.PublishAsync(
                    new SaveImportedContactCommand(
                        ImportedContactId.Create(input.UserId, phone),
                        input.UserId,
                        phoneContact),
                    default);
            }

            if (userId > 0)
            {
                await commandBus.PublishAsync(
                    new CreateContactCommand(
                        ContactId.Create(input.UserId, userId),
                        input.UserId,
                        userId,
                        phone,
                        firstName,
                        lastName,
                        false,
                        updateNote,
                        noteText,
                        noteEntities),
                    default);

                importedList.Add(new TImportedContact
                {
                    ClientId = item.ClientId,
                    UserId = userId
                });
                importedUserIds.Add(userId);
            }
            else if (!hasRegisteredAccount)
            {
                unresolvedForPopularInvites.Add((item.ClientId, phone));
            }
        }

        var popularInvites = new List<IPopularContact>();
        if (unresolvedForPopularInvites.Count > 0)
        {
            var unresolvedPhones = unresolvedForPopularInvites
                .Select(x => x.Phone)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var importerCounts = await queryProcessor.ProcessAsync(
                new GetImportedContactCountsByPhonesQuery(unresolvedPhones));

            foreach (var (clientId, phone) in unresolvedForPopularInvites)
            {
                if (importerCounts.TryGetValue(phone, out var importers) && importers > 0)
                {
                    popularInvites.Add(new TPopularContact
                    {
                        ClientId = clientId,
                        Importers = importers
                    });
                }
            }
        }

        var distinctImportedUserIds = importedUserIds.Distinct().ToList();
        var users = distinctImportedUserIds.Count == 0
            ? []
            : await userConverterService.GetUserListAsync(
                input,
                distinctImportedUserIds,
                skipSetContactProperties: false,
                skipCheckPrivacy: false);

        if (distinctImportedUserIds.Count > 0)
        {
            var updates = new List<IUpdate>(distinctImportedUserIds.Count);
            var extraUsers = users.Cast<IUser>().ToList();
            var seenUserIds = distinctImportedUserIds.ToHashSet();
            var selfPeer = new Peer(PeerType.User, input.UserId);

            foreach (var targetUserId in distinctImportedUserIds)
            {
                var built = await peerSettingsService.BuildAsync(input, new Peer(PeerType.User, targetUserId), input.Layer);
                updates.Add(new TUpdatePeerSettings
                {
                    Peer = new TPeerUser { UserId = targetUserId },
                    Settings = built.Settings
                });
                foreach (var extra in built.Users)
                {
                    if (extra is TUser tu && seenUserIds.Add(tu.Id))
                    {
                        extraUsers.Add(extra);
                    }
                }

                await peerSettingsService.PushUpdateAsync(targetUserId, selfPeer);
                await objectMessageSender.PushMessageToPeerAsync(
                    new Peer(PeerType.User, targetUserId),
                    new TUpdates
                    {
                        Updates = new TVector<IUpdate>(new TUpdateUser { UserId = input.UserId }),
                        Users = new TVector<IUser>(),
                        Chats = new TVector<IChat>(),
                        Date = now,
                        Seq = 0
                    });
            }

            await objectMessageSender.PushMessageToPeerAsync(
                selfPeer,
                new TUpdates
                {
                    Updates = new TVector<IUpdate>(updates),
                    Users = new TVector<IUser>(extraUsers),
                    Chats = new TVector<IChat>(),
                    Date = now,
                    Seq = 0
                });
        }

        return new TImportedContacts
        {
            Imported = new TVector<IImportedContact>(importedList),
            PopularInvites = new TVector<IPopularContact>(popularInvites),
            RetryContacts = new TVector<long>(retryContacts),
            Users = new TVector<IUser>(users)
        };
    }

    private static TImportedContacts EmptyResult() => new()
    {
        Imported = [],
        PopularInvites = [],
        RetryContacts = [],
        Users = []
    };
}
