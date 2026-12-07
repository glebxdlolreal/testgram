namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;

/// <summary>
/// Removes all saved/imported phone contacts on the server (clearing <c>saved_count</c> and unregistered contacts while preserving registered Telegram contacts).
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.resetSaved"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ResetSavedHandler(
    ICommandBus commandBus,
    IQueryProcessor queryProcessor,
    IObjectMessageSender objectMessageSender)
    : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestResetSaved, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Contacts.RequestResetSaved obj)
    {
        var importedContacts = await queryProcessor.ProcessAsync(
            new GetImportedContactsByUserIdQuery(input.UserId),
            CancellationToken.None);

        foreach (var contact in importedContacts)
        {
            await commandBus.PublishAsync(
                new DeleteImportedContactCommand(
                    ImportedContactId.Create(input.UserId, contact.Phone),
                    input.UserId,
                    contact.Phone),
                default);
        }

        await objectMessageSender.PushMessageToPeerAsync(
            new Peer(PeerType.User, input.UserId),
            new TUpdates
            {
                Updates = new TVector<IUpdate>(new TUpdateContactsReset()),
                Users = new TVector<IUser>(),
                Chats = new TVector<IChat>(),
                Date = CurrentDate,
                Seq = 0
            },
            excludeAuthKeyId: input.PermAuthKeyId);

        return new TBoolTrue();
    }
}
