namespace MyTelegram.Converters.Responses.LatestLayer;

internal sealed class MessageServiceResponseConverter : IMessageServiceResponseConverter, ITransientDependency
{
    public int Layer => Layers.LayerLatest;

    public TMessageService ToLayeredData(TMessageService obj)
    {
        return obj;
    }
}