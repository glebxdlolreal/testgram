namespace MyTelegram.Messenger.Converters.ConverterServices.Contacts;

public interface ISearchConverterService
{
    IFound ToFound(IRequestWithAccessHashKeyId request, SearchContactOutput output, int layer);

    Task<IFound> ToFoundAsync(IRequestWithAccessHashKeyId request, SearchContactOutput output, int layer) =>
        Task.FromResult(ToFound(request, output, layer));
}
