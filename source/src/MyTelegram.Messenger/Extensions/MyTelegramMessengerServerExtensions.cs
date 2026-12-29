using EventFlow.Core.Caching;
using EventFlow.MongoDB.Extensions;
using MyTelegram.Caching.Redis;
using MyTelegram.Converters.Extensions;
using MyTelegram.Messenger.NativeAot;
using MyTelegram.Messenger.Services.ApiApps;
using MyTelegram.Messenger.Services.RpcFlood;
using MyTelegram.QueryHandlers.MongoDB;
using MyTelegram.ReadModel.MongoDB;
using MyTelegram.ReadModel.ReadModelLocators;
using MyTelegram.Services.ApiApps;
using MyTelegram.Services.NativeAot;
using ChannelFullReadModel = MyTelegram.ReadModel.MongoDB.ChannelFullReadModel;
using ChannelReadModel = MyTelegram.ReadModel.MongoDB.ChannelReadModel;
using PhotoReadModel = MyTelegram.ReadModel.MongoDB.PhotoReadModel;
using PtsForAuthKeyIdReadModel = MyTelegram.ReadModel.MongoDB.PtsForAuthKeyIdReadModel;
using PtsReadModel = MyTelegram.ReadModel.MongoDB.PtsReadModel;
using UserReadModel = MyTelegram.ReadModel.MongoDB.UserReadModel;

namespace MyTelegram.Messenger.Extensions;

public static class MyTelegramMessengerServerExtensions
{
    public static IServiceCollection AddMyTelegramMessengerServices(this IServiceCollection services)
    {
        SerializerObjectMappings.CreateConstructIdToTypeMappingsFromAssembly(typeof(MyTelegram.Messenger.Services.Wallets.RequestInvokeWithWalletNetwork).Assembly);
        services.RegisterMongoDbSerializer();
        services.RegisterServices();
        services.AddMyTelegramHandlerServices();
        services.AddSingleton<MyTelegram.Messenger.Services.AppConfig.RpcFeaturePolicy>();
        services.AddSingleton<MyTelegram.Messenger.Services.Auth.SessionAuthorizationPolicy>();
        services.AddSingleton<IRpcFeaturePolicy>(sp => sp.GetRequiredService<MyTelegram.Messenger.Services.Auth.SessionAuthorizationPolicy>());
        services.AddSingleton<IRpcSessionGuard>(sp => sp.GetRequiredService<MyTelegram.Messenger.Services.Auth.SessionAuthorizationPolicy>());
        services.AddOptions<RpcFloodOptions>().BindConfiguration("App:RpcFlood")
            .Validate(o => o.IsValid(), "RPC flood capacity must be 1..1000000 and period 1..86400 seconds.")
            .ValidateOnStart();
        services.AddSingleton<IRpcFloodLimiter, RedisRpcFloodLimiter>();
        services.AddMyEventFlow();
        services.AddMyTelegramConverters();
        services.AddSingleton<MyTelegram.Messenger.Services.Pts.IChannelPtsAllocator,
            MyTelegram.Messenger.Services.Pts.DurableChannelPtsAllocator>();
        services.AddSingleton<MyTelegram.Messenger.Services.Impl.IUserPtsAllocator,
            MyTelegram.Messenger.Services.Impl.MongoUserPtsAllocator>();
        services.AddSingleton<MyTelegram.Messenger.Services.Impl.IGlobalSeqNoAllocator,
            MyTelegram.Messenger.Services.Impl.MongoGlobalSeqNoAllocator>();

        services.AddTransient<IChatInviteLinkHelper, ChatInviteLinkHelper>();
        services.AddSingleton(typeof(IDomainEventCacheHelper<>), typeof(DomainEventCacheHelper<>));
        services.AddSingleton<IWebTokenAuthCacheHelper, WebTokenAuthCacheHelper>();
        services.AddSingleton<ApiAppService>();
        services.AddSingleton<IApiAppService>(sp => sp.GetRequiredService<ApiAppService>());
        services.AddSingleton<IApiAppLookup>(sp => sp.GetRequiredService<ApiAppService>());
        //services.AddSingleton(typeof(IReadModelCacheHelper<>), typeof(ReadModelCacheHelper<>));
        services.AddSingleton(typeof(IInMemoryRepository<,>), typeof(InMemoryRepository<,>));

        services.AddTransient<ICachedReadModelManager, MultipleAggregateCachedReadModelManager<IUserReadModel, UserReadModel, IUserReadModelLocator>>();
        services.AddTransient<ICachedReadModelManager, MultipleAggregateCachedReadModelManager<IChannelReadModel, ChannelReadModel, IChannelReadModelLocator>>();
        services.AddTransient<ICachedReadModelManager, SingleAggregateCachedReadModelManager<IPhotoReadModel, PhotoReadModel>>();
        services.AddTransient<ICachedReadModelManager, MultipleAggregateCachedReadModelManager<IChannelFullReadModel, ChannelFullReadModel, IChannelFullReadModelLocator>>();
        services.AddTransient<ICachedReadModelManager, SingleAggregateCachedReadModelManager<IPtsReadModel, PtsReadModel>>();
        services.AddTransient<ICachedReadModelManager, SingleAggregateCachedReadModelManager<IPtsForAuthKeyIdReadModel, PtsForAuthKeyIdReadModel>>();

        services.AddCacheJsonSerializer(jsonOptions =>
        {
            jsonOptions.TypeInfoResolverChain.Add(MyJsonSerializeContext.Default);
            jsonOptions.TypeInfoResolverChain.Add(MyMessengerJsonContext.Default);
            jsonOptions.AddLegacyReplyMarkupCompat();
        });

        services.AddSystemTextJson(options =>
        {
            options.TypeInfoResolverChain.Add(MyMessengerJsonContext.Default);
        });

        return services;
    }
}
