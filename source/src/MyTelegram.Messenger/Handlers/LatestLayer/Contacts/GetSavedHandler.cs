using MyTelegram.Messenger.Services;
using MyTelegram.Messenger.Services.Contacts;
using MyTelegram.Messenger.Services.Takeout;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;

/// <summary>
/// Get all contacts, requires a <a href="https://corefork.telegram.org/api/takeout">takeout session, see here » for more info</a>.
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.getSaved"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetSavedHandler(
    IQueryProcessor queryProcessor,
    ITakeoutSessionResolver? takeoutSessionResolver = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestGetSaved, TVector<MyTelegram.Schema.ISavedContact>>
{
    protected override async Task<TVector<MyTelegram.Schema.ISavedContact>> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Contacts.RequestGetSaved obj)
    {
        var takeout = TakeoutContext.CurrentSession ??
                      (takeoutSessionResolver != null ? await takeoutSessionResolver.ResolveAsync(input) : null);
        if (takeout is not { Contacts: true })
        {
            RpcErrors.RpcErrors403.TakeoutRequired.ThrowRpcError();
        }

        var importedContacts = await queryProcessor.ProcessAsync(new GetImportedContactsByUserIdQuery(input.UserId), CancellationToken.None);

        var result = new TVector<ISavedContact>();
        var seenPhones = new HashSet<string>(StringComparer.Ordinal);

        // contacts.getSaved exports the user's synced phonebook (ImportedContactReadModel), matching
        // getContacts.saved_count and resetSaved semantics without leaking deleted/non-phonebook contacts.
        foreach (var item in importedContacts)
        {
            var normalized = ContactPhoneHelper.NormalizePhone(item.Phone);
            if (!string.IsNullOrEmpty(normalized) && !seenPhones.Add(normalized))
            {
                continue;
            }

            result.Add(new TSavedPhoneContact
            {
                Phone = item.Phone,
                FirstName = item.FirstName,
                LastName = item.LastName ?? string.Empty,
                Date = item.Date
            });
        }

        return result;
    }
}
