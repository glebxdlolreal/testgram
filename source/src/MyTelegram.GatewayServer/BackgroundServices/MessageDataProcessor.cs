using MyTelegram.LayerTranscoding.MtProto;

namespace MyTelegram.GatewayServer.BackgroundServices;

public class MessageDataProcessor(
    IEventBus eventBus,
    IClientDataSender clientDataSender,
    IGatewayKeyGuard guard,
    MtProtoLayerProxy? layerProxy = null, PushConnectionStore? pushConnections = null)
    : IDataProcessor<UnencryptedMessage>,
        IDataProcessor<EncryptedMessage>, ITransientDependency
{
    // 0x6c, 0xfe, 0xff, 0xff (-404 AuthKeyNotFound)
    private static readonly byte[] AuthKeyNotFoundData = [0x6c, 0xfe, 0xff, 0xff];

    public async Task ProcessAsync(EncryptedMessage data, CancellationToken cancellationToken = default)
    {
        try
        {
            var error = guard.Check(data.AuthKeyId);
            if (!error.IsEmpty)
            {
                await clientDataSender.SendAsync(new EncryptedMessageResponse(data.AuthKeyId, error, data.ConnectionId, 2));
                return;
            }

            if (layerProxy != null)
            {
                var result = await layerProxy.TransformClientToServerWithStatusAsync(data, cancellationToken).ConfigureAwait(false);
                error = guard.Check(data.AuthKeyId);
                if (result.AuthKeyNotFound || !error.IsEmpty)
                {
                    var response = new EncryptedMessageResponse(data.AuthKeyId,
                        error.IsEmpty ? AuthKeyNotFoundData : error, data.ConnectionId, 2);
                    await clientDataSender.SendAsync(response).ConfigureAwait(false);
                    return;
                }

                await eventBus.PublishAsync(result.Message).ConfigureAwait(false);
                if (pushConnections != null && result.PushSessionId != 0)
                    await pushConnections.TrackAsync(data.ConnectionId, data.AuthKeyId, result.PushSessionId);
            }
            else
            {
                await eventBus.PublishAsync(data).ConfigureAwait(false);
            }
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
