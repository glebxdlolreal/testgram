namespace MyTelegram.Messenger.Converters.ConverterServices;

public class LangPackStringConverterService(ILayeredService<ILangPackStringConverter> langPackStringLayeredService) : ILangPackStringConverterService, ITransientDependency
{
    public ILangPackString ToLangPackString(LanguageTextItem item)
    {
        return langPackStringLayeredService.GetConverter(Layers.LayerLatest).ToLangPackString(item);
    }

    public TVector<ILangPackString> ToLangPackStrings(IReadOnlyCollection<LanguageTextItem> items)
    {
        return langPackStringLayeredService.GetConverter(Layers.LayerLatest).ToLangPackStrings(items);
    }
}
