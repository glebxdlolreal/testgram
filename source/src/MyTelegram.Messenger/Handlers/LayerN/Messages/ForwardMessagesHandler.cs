using MyTelegram.Messenger.Handlers.LatestLayer.Messages;
using MyTelegram.Schema.Messages;

namespace MyTelegram.Messenger.Handlers.LatestLayer.LayerN.Messages;

/// <summary>
/// Sole handler for legacy <c>messages.forwardMessages#41d41ade</c>.
/// Inherits <see cref="ForwardRequestToNewHandler{TOldLayerRequestData,TNewLayerRequestData}"/>
/// (<see cref="BaseObjectHandler{TInput,TOutput}"/>) so the inner <see cref="LatestLayer.Messages.ForwardMessagesHandler"/>'s
/// <see cref="TRpcResult"/> is returned directly without double-wrapping.
/// Handles both <see cref="MyTelegram.Schema.Messages.LayerN.RequestForwardMessages"/> and
/// <see cref="RequestForwardMessagesLegacy"/> regardless of which type the schema serializer selects for <c>0x41d41ade</c>.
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
    public override async Task<IObject> HandleAsync(IRequestInput requestInput, IObject obj)
    {
        if (obj is RequestForwardMessagesLegacy legacy)
        {
            var converted = ForwardMessagesLegacyMapper.ToLatestRequest(legacy);
            if (handlerHelper.TryGetHandler(converted.ConstructorId, out var handler))
            {
                return await handler.HandleAsync(requestInput, converted);
            }

            RpcErrors.RpcErrors400.MethodInvalid.ThrowRpcError();
            return null!;
        }

        return await base.HandleAsync(requestInput, obj);
    }
}
