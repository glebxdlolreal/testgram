using MyTelegram.Schema.Messages;

namespace MyTelegram.Messenger.Handlers.LatestLayer.LayerN.Messages;

/// <summary>
/// Sole handler for legacy <c>messages.forwardMessages#41d41ade</c>.
/// Inherits <see cref="ForwardRequestToNewHandler{TOldLayerRequestData,TNewLayerRequestData}"/>
/// (<see cref="BaseObjectHandler{TInput,TOutput}"/>) so the inner <see cref="LatestLayer.Messages.ForwardMessagesHandler"/>'s
/// <see cref="TRpcResult"/> is returned directly without double-wrapping.
/// </summary>
internal sealed class ForwardMessagesHandler(
    IHandlerHelper handlerHelper,
    IRequestConverter<MyTelegram.Schema.Messages.LayerN.RequestForwardMessages,
        RequestForwardMessages> dataConverter)
    : ForwardRequestToNewHandler<
        MyTelegram.Schema.Messages.LayerN.RequestForwardMessages,
        RequestForwardMessages
    >(handlerHelper, dataConverter)
{
}
