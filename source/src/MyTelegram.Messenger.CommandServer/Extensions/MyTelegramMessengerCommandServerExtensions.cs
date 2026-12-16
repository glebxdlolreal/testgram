using EventFlow.Core.Caching;
using EventFlow.MongoDB.Extensions;
using MyTelegram.EventBus.Extensions;
using MyTelegram.EventBus.RabbitMQ;
using MyTelegram.EventFlow.MongoDB.Extensions;
using MyTelegram.Messenger.CommandServer.EventHandlers;
using MyTelegram.Messenger.NativeAot;
using MyTelegram.QueryHandlers.MongoDB;
using MyTelegram.ReadModel.MongoDB;
using MyTelegram.Services.Extensions;

namespace MyTelegram.Messenger.CommandServer.Extensions;
public static class MyTelegramMessengerCommandServerExtensions
{
    public static void AddEventHandlers(this IServiceCollection services)
    {
        services.AddSubscription<MessengerCommandDataReceivedEvent, MessengerEventHandler>();
        services.AddSubscription<NewDeviceCreatedEvent, MessengerEventHandler>();
        services.AddSubscription<BindUserIdToAuthKeyIntegrationEvent, MessengerEventHandler>();
        services.AddSubscription<AuthKeyUnRegisteredIntegrationEvent, MessengerEventHandler>();
        services.AddSubscription<UserIsOnlineEvent, MessengerEventHandler>();

        // session-server >= 1.49.237.1209 no longer publishes NewPtsMessageHasSentEvent,
        // RpcMessageHasSentEvent, or AcksDataReceivedEvent; GlobalSeqNo advancement is handled
        // directly on getDifference/getChannelDifference.
        services.AddSubscription<MyTelegram.Messenger.Services.Premium.PremiumBotCallbackRequestedEvent, PremiumBotEventHandler>();
        services.AddSubscription<MyTelegram.Messenger.Services.Premium.PremiumBotPaymentSettledEvent, PremiumBotEventHandler>();
        services.AddSubscription<MyTelegram.Messenger.Services.Premium.PremiumWelcomeRequestedEvent, PremiumBotEventHandler>();
        services.AddSubscription<MyTelegram.Messenger.Services.Bots.BotRequestedPeerEvent, BotRequestedPeerEventHandler>();
        services.AddSubscription<MyTelegram.Messenger.Services.Bots.SendWebViewMessageCommandEvent, BotWebEventCommandEventHandler>();
        services.AddSubscription<MyTelegram.Messenger.Services.Bots.UpdateBotUserEmojiStatusCommandEvent, BotWebEventCommandEventHandler>();
        services.AddSubscription<MyTelegram.Messenger.Services.Bots.BotUserChangedEvent, MyTelegram.Messenger.Services.Bots.BotUserChangedEventHandler>();
        services.AddSubscription<MyTelegram.Messenger.Services.Caching.ChannelCacheInvalidatedEvent, MyTelegram.Messenger.Services.Caching.ChannelCacheInvalidatedEventHandler>();
        services.AddSubscription<MyTelegram.Messenger.Services.Caching.UserCacheInvalidatedEvent, MyTelegram.Messenger.Services.Caching.UserCacheInvalidatedEventHandler>();
        services.AddSubscription<MyTelegram.Messenger.Services.Caching.UserStatusSyncEvent, MyTelegram.Messenger.Services.Caching.UserStatusSyncEventHandler>();
        services.AddSubscription<MyTelegram.Messenger.Services.Business.BusinessIncomingMessageEvent, BusinessAutoReplyEventHandler>();
        services.AddSubscription<WebPortalLoginCodeRequestedEvent, WebPortalEventHandler>();
        services.AddSubscription<WebPortalDeleteAccountRequestedEvent, WebPortalEventHandler>();
        services.AddSubscription<BotFatherWebRequest, WebPortalEventHandler>();
        services.AddSubscription<ApiAppCacheInvalidatedEvent, WebPortalEventHandler>();

    }

    public static void AddMyTelegramMessengerCommandServer(this IServiceCollection services,
        Action<IEventFlowOptions>? configure = null)
    {
        services.RegisterServices();
        services.AddMyTelegramMessengerServices();

        services.AddEventFlow(options =>
        {
            options.AddDefaults(typeof(MyTelegramMessengerServerExtensions).Assembly);
            options.AddDefaults(typeof(MyTelegram.Domain.Specs).Assembly);
            options.Configure(c => { c.IsAsynchronousSubscribersEnabled = true; });

            options.UseMongoDbEventStore();
            options.UseMongoDbSnapshotStore();

            options.AddMyTelegramMongoDbReadModel();
            // CommandServer also publishes CreateUpdatesCommand directly (BotUpdatesSender, SecretChatUpdateDispatcher),
            // so UpdatesAggregate must project into UpdatesReadModel here too or offline bots/devices miss them in getDifference.
            options.UseMongoDbReadModel<
                MyTelegram.Domain.Aggregates.Updates.UpdatesAggregate,
                MyTelegram.Domain.Aggregates.Updates.UpdatesId,
                MyTelegram.ReadModel.MongoDB.UpdatesReadModel>();
            // Antispam completions are committed here; without this projection their updates row never
            // appears and the channel stays blocked behind the pending publication reservation.
            MyTelegram.EventFlow.MongoDB.Extensions.MyMongoDbOptionsExtensions.UseMongoDbReadModel<
                MyTelegram.ReadModel.MongoDB.UpdatesReadModel,
                MyTelegram.ReadModel.ReadModelLocators.IAntiSpamCompletionUpdatesReadModelLocator>(options);
            options.AddMongoDbQueryHandlers();

            options.AddSystemTextJson(jsonSerializerOptions =>
            {
                jsonSerializerOptions.AddSingleValueObjects(
                    new EventFlow.SystemTextJsonSingleValueObjectConverter<CacheKey>());
                jsonSerializerOptions.TypeInfoResolverChain.Add(MyMessengerJsonContext.Default);
            });
            configure?.Invoke(options);
        });
        services.AddEventStoreMongoDbContext();
        services.AddReadModelMongoDbContext();
        services.AddSingleton<IRabbitMqPartitionKeyResolver, MessengerRabbitMqPartitionKeyResolver>();
        services.AddEventHandlers();
    }
}
