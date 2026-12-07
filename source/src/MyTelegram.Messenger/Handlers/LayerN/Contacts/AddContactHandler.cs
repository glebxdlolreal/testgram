namespace MyTelegram.Messenger.Handlers.LatestLayer.LayerN.Contacts;

/// <summary>
/// Add an existing telegram user as contact (Layer 133-215 constructor).
/// <para>See <a href="https://corefork.telegram.org/method/contacts.addContact" /></para>
/// </summary>
internal sealed class AddContactHandler(
    IHandlerHelper handlerHelper,
    IRequestConverter<MyTelegram.Schema.Contacts.LayerN.RequestAddContact,
        MyTelegram.Schema.Contacts.RequestAddContact> dataConverter)
    : ForwardRequestToNewHandler<
            MyTelegram.Schema.Contacts.LayerN.RequestAddContact,
            MyTelegram.Schema.Contacts.RequestAddContact
        >(handlerHelper, dataConverter), IDistinctObjectHandler
{
}
