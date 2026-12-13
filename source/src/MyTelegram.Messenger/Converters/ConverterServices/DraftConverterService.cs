namespace MyTelegram.Messenger.Converters.ConverterServices;

public class DraftConverterService(ILayeredService<IDraftMessageConverter> draftMessageLayeredService,
    IMessageMediaResponseService messageMediaResponseService
) : ITransientDependency, IDraftConverterService
{
    public IDraftMessage ToDraftMessage(IDraftReadModel draftReadModel)
    {
        var draftMessage = draftMessageLayeredService.GetConverter(Layers.LayerLatest).ToDraftMessage(draftReadModel);
        if (draftMessage is TDraftMessage full) full.Media = messageMediaResponseService.ToLayeredData(draftReadModel.Draft.Media2, Layers.LayerLatest);

        return draftMessage;
    }
}