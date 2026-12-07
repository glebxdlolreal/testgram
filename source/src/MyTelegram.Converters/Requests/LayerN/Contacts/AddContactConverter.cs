using MyTelegram.Schema.Contacts.LayerN;

namespace MyTelegram.Converters.Requests.LayerN.Contacts;

internal sealed class AddContactConverter
    : IRequestConverter<
        RequestAddContact,
        Schema.Contacts.RequestAddContact
    >, ITransientDependency
{
    public Schema.Contacts.RequestAddContact ToLatestLayerData(IRequestInput request, RequestAddContact obj)
    {
        return new Schema.Contacts.RequestAddContact
        {
            AddPhonePrivacyException = obj.AddPhonePrivacyException,
            Id = obj.Id,
            FirstName = obj.FirstName,
            LastName = obj.LastName,
            Phone = obj.Phone,
            Note = null
        };
    }
}
