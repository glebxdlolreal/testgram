using MyTelegram.Schema.Messages.LayerN;

namespace MyTelegram.Converters.Requests.LayerN.Messages;

internal sealed class ToggleNoForwardsConverter
    : IRequestConverter<
        RequestToggleNoForwards,
        Schema.Messages.RequestToggleNoForwards
    >, ITransientDependency
{
    public Schema.Messages.RequestToggleNoForwards ToLatestLayerData(IRequestInput request,
        RequestToggleNoForwards obj)
    {
        return new Schema.Messages.RequestToggleNoForwards
        {
            Peer = obj.Peer,
            Enabled = obj.Enabled,
            RequestMsgId = null
        };
    }
}
