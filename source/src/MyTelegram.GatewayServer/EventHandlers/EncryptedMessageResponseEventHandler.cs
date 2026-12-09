using MyTelegram.LayerTranscoding.MtProto;

namespace MyTelegram.GatewayServer.EventHandlers;

public class EncryptedMessageResponseEventHandler(
    IClientDataSender clientDataSender,
    MtProtoLayerProxy? layerProxy = null)
    : IEventHandler<EncryptedMessageResponse>, ITransientDependency
{
    public async Task HandleEventAsync(EncryptedMessageResponse eventData)
    {
        var outbound = layerProxy != null
            ? await layerProxy.TransformServerToClientAsync(eventData).ConfigureAwait(false)
            : eventData;

        // If transcoding allocated a new buffer, release the original rented MemoryOwner immediately
        // because downstream queue consumers will dispose outbound.MemoryOwner (null).
        if (!ReferenceEquals(outbound, eventData))
        {
            eventData.MemoryOwner?.Dispose();
        }

        await clientDataSender.SendAsync(outbound).ConfigureAwait(false);
    }
}
