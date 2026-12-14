namespace MyTelegram.GatewayServer.BackgroundServices;

public class ClientDisconnectedDataProcessor(IEventBus eventBus, PushConnectionStore? pushConnections = null) : IDataProcessor<ClientDisconnectedEvent>, ITransientDependency
{
    public async Task ProcessAsync(ClientDisconnectedEvent data, CancellationToken cancellationToken = default)
    {
        await eventBus.PublishAsync(data);
        if (pushConnections != null) await pushConnections.DisconnectAsync(data.ConnectionId);
    }
}