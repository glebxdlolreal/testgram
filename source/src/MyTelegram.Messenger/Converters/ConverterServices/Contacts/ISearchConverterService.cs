namespace MyTelegram.Messenger.Converters.ConverterServices.Contacts;

public interface ISearchConverterService
{
    IFound ToFound(IRequestWithAccessHashKeyId request, SearchContactOutput output);

    Task<IFound> ToFoundAsync(IRequestWithAccessHashKeyId request, SearchContactOutput output) =>
        Task.FromResult(ToFound(request, output));
}
