namespace MyTelegram.Converters.Responses.LatestLayer;

internal sealed class UserResponseConverter : IUserResponseConverter, ITransientDependency
{
    public int Layer => Layers.LayerLatest;

    public TUser ToLayeredData(TUser obj)
    {
        return obj;
    }
}