namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;

/// <summary>
/// Get the telegram IDs of all contacts.<br/>
/// Returns an array of Telegram user IDs for all contacts (0 if a contact does not have an associated Telegram account or have hidden their account using privacy settings).
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.getContactIDs"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetContactIDsHandler(
    IQueryProcessor queryProcessor,
    IUserAppService userAppService)
    : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestGetContactIDs, TVector<int>>
{
    protected override async Task<TVector<int>> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Contacts.RequestGetContactIDs obj)
    {
        var contactIds = await queryProcessor.ProcessAsync(new GetContactUserIdListQuery(input.UserId));
        var importedContacts = await queryProcessor.ProcessAsync(new GetImportedContactsByUserIdQuery(input.UserId));

        var distinctContactIds = contactIds.Where(id => id > 0).Distinct().ToList();
        var activeContactIds = new List<int>();
        if (distinctContactIds.Count > 0)
        {
            var users = await userAppService.GetListAsync(distinctContactIds);
            foreach (var user in users.Where(u => u.IsDeleted != true).OrderBy(u => u.UserId))
            {
                activeContactIds.Add((int)user.UserId);
            }
        }

        var unresolvedCount = importedContacts.Count(p => p.TargetUserId <= 0);
        for (var i = 0; i < unresolvedCount; i++)
        {
            activeContactIds.Add(0);
        }

        return [.. activeContactIds];
    }
}
