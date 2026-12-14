namespace MyTelegram.Messenger.Services.Interfaces;
public interface IAppConfigHelper
{
    IJSONValue GetAppConfig();

    int GetAppConfigHash();

    (IJSONValue Config, int Hash) GetSnapshot() => (GetAppConfig(), GetAppConfigHash());

    bool HasExplicitOverride(string key) => false;

    event Action<int>? ConfigChanged
    {
        add { }
        remove { }
    }
}
