namespace MyTelegram.Messenger.Converters.ConverterServices;

public interface IDialogConverterService
{
    IDialogs ToDialogs(IRequestWithAccessHashKeyId request, GetDialogOutput output);
    IPeerDialogs ToPeerDialogs(IRequestWithAccessHashKeyId request, GetDialogOutput output);
}