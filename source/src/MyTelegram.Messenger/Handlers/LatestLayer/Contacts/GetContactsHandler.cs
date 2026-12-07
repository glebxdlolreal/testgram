using MyTelegram.Messenger.Services.Contacts;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;

/// <summary>
/// Returns the current user's contact list.
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.getContacts"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetContactsHandler(
    IQueryProcessor queryProcessor,
    IUserConverterService userConverterService,
    IUserAppService userAppService)
    : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestGetContacts, MyTelegram.Schema.Contacts.IContacts>
{
    protected override async Task<IContacts> HandleCoreAsync(IRequestInput input, RequestGetContacts obj)
    {
        var contactReadModels = await queryProcessor.ProcessAsync(new GetContactsByUserIdQuery(input.UserId), CancellationToken.None);
        var savedCount = await queryProcessor.ProcessAsync(new GetImportedContactCountByUserIdQuery(input.UserId), CancellationToken.None);

        var targetUserIds = contactReadModels
            .Select(p => p.TargetUserId)
            .Where(id => id > 0)
            .Distinct()
            .ToList();

        var userReadModels = targetUserIds.Count == 0
            ? []
            : await userAppService.GetListAsync(targetUserIds);

        // Exclude deleted/non-existent accounts from the active contact list and sort ascending
        // to match the exact order TDLib/Android/iOS hash with.
        var validUserIds = userReadModels
            .Where(u => u.IsDeleted != true)
            .Select(u => u.UserId)
            .Distinct()
            .OrderBy(id => id)
            .ToList();

        var hash = ContactPhoneHelper.ComputeContactsHash(savedCount, validUserIds);
        if (obj.Hash != 0 && obj.Hash == hash)
        {
            return new TContactsNotModified();
        }

        if (validUserIds.Count == 0)
        {
            return new TContacts
            {
                Contacts = [],
                Users = [],
                SavedCount = savedCount
            };
        }

        var conversionContactReadModels = await queryProcessor.ProcessAsync(
            new GetContactListQuery(input.UserId, validUserIds), CancellationToken.None);

        var mutualContactUserIds = conversionContactReadModels
            .Where(p => p.TargetUserId == input.UserId)
            .Select(p => p.SelfUserId)
            .ToHashSet();

        var userList = await userConverterService.GetUserListAsync(
            input,
            validUserIds,
            skipSetContactProperties: false,
            skipCheckPrivacy: false,
            layer: input.Layer);

        var usersById = userList.ToDictionary(u => u.Id);
        var orderedContacts = new TVector<IContact>();
        var orderedUsers = new TVector<IUser>();

        foreach (var userId in validUserIds)
        {
            if (!usersById.TryGetValue(userId, out var user))
            {
                continue;
            }

            orderedContacts.Add(new TContact
            {
                UserId = userId,
                Mutual = mutualContactUserIds.Contains(userId)
            });
            orderedUsers.Add(user);
        }

        return new TContacts
        {
            Contacts = orderedContacts,
            Users = orderedUsers,
            SavedCount = savedCount
        };
    }
}
