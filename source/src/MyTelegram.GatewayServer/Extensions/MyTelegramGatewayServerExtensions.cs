using MyTelegram.EventBus.Extensions;
using MyTelegram.EventBus.RabbitMQ;
using MyTelegram.LayerTranscoding.Extensions;
using MyTelegram.LayerTranscoding.MtProto;
using MyTelegram.MTProto.Extensions;

namespace MyTelegram.GatewayServer.Extensions;

public static class MyTelegramGatewayServerExtensions
{
    public static void AddMyTelegramGatewayServer(this IServiceCollection services)
    {
        services.RegisterServices(typeof(MyTelegramGatewayServerExtensions).Assembly);
        services.AddMyTelegramMtProto();
        services.AddMyTelegramCoreServices();
        services.AddSingleton<IRabbitMqPartitionKeyResolver, GatewayRabbitMqPartitionKeyResolver>();
        services.AddSingleton<PushConnectionStore>();
        services.AddSingleton<GatewayAuthKeyAndLayerStore>();
        services.AddSingleton<IAuthKeyStore>(sp => sp.GetRequiredService<GatewayAuthKeyAndLayerStore>());
        services.AddSingleton<ISessionLayerStore>(sp => sp.GetRequiredService<GatewayAuthKeyAndLayerStore>());
        services.AddMyTelegramLayerTranscoding();
        services.AddEventHandlers();
    }

    public static void AddEventHandlers(this IServiceCollection services)
    {
        services.AddSubscription<EncryptedMessageResponse, EncryptedMessageResponseEventHandler>();
        services.AddSubscription<UnencryptedMessageResponse, UnencryptedMessageResponseEventHandler>();
        services.AddSubscription<AuthKeyCreatedIntegrationEvent, AuthKeyCreatedEventHandler>();
        services.AddSubscription<AuthKeyNotFoundEvent, AuthKeyNotFoundEventHandler>();
        services.AddSubscription<TransportErrorEvent, TransportErrorEventHandler>();
        services.AddSubscription<PingTimeoutEvent, PingTimeoutEventHandler>();
        services.AddSubscription<QuickAckEvent, QuickAckEventHandler>();
    }
}