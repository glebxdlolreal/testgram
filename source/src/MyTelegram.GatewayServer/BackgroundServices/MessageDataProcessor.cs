using MyTelegram.LayerTranscoding.MtProto;

namespace MyTelegram.GatewayServer.BackgroundServices;

public class MessageDataProcessor(
    IEventBus eventBus,
    MtProtoLayerProxy? layerProxy = null)
    : IDataProcessor<UnencryptedMessage>,
        IDataProcessor<EncryptedMessage>, ITransientDependency
{
    public async Task ProcessAsync(EncryptedMessage data, CancellationToken cancellationToken = default)
    {
        try
        {
            var outbound = layerProxy != null
                ? await layerProxy.TransformClientToServerAsync(data, cancellationToken).ConfigureAwait(false)
                : data;
            await eventBus.PublishAsync(outbound).ConfigureAwait(false);
        }
        finally
        {
            data.MemoryOwner?.Dispose();
        }
    }

    public async Task ProcessAsync(UnencryptedMessage data, CancellationToken cancellationToken = default)
    {
        try
        {
            await eventBus.PublishAsync(data).ConfigureAwait(false);
        }
        finally
        {
            data.MemoryOwner?.Dispose();
        }
    }
}
