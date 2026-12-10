namespace MyTelegram.Converters.Responses.LatestLayer;

internal sealed class MessageResponseConverter : IMessageResponseConverter, ITransientDependency
{
    public int Layer => Layers.LayerLatest;

    public TMessage ToLayeredData(TMessage obj)
    {
        return obj;
    }
}