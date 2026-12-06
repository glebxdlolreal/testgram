namespace MyTelegram.Messenger.Handlers.LatestLayer.LayerN.Messages;

internal sealed class ToggleNoForwardsHandler(
    IHandlerHelper handlerHelper,
    IRequestConverter<MyTelegram.Schema.Messages.LayerN.RequestToggleNoForwards,
        MyTelegram.Schema.Messages.RequestToggleNoForwards> dataConverter)
    : ForwardRequestToNewHandler<
            MyTelegram.Schema.Messages.LayerN.RequestToggleNoForwards,
            MyTelegram.Schema.Messages.RequestToggleNoForwards
        >(handlerHelper, dataConverter), IDistinctObjectHandler
{
}
