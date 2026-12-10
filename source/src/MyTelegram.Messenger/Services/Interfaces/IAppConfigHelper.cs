namespace MyTelegram.Messenger.Services.Interfaces;
public interface IAppConfigHelper
{
    IJSONValue GetAppConfig();

    int GetAppConfigHash();

    bool HasExplicitOverride(string key) => false;

    event Action<int>? ConfigChanged
    {
        add { }
        remove { }
    }
}
