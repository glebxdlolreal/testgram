using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services.FeedRanking;
using MyTelegram.Messenger.Services.Widgets;
using MyTelegram.QueryHandlers.MongoDB.Messaging;

namespace MyTelegram.Messenger.Extensions;

/// <summary>
/// Standalone DI and options registration helper for Track 2 services
/// (Channels, Ownership Transfer, Legacy Basic Groups, Forums, History TTL,
/// WebPage Previews, AI Compose/Summarize via sosun.xie.su, Emoji URL, and Inline Bot Message Editing).
/// Call <c>services.AddTrack2Services(ctx.Configuration)</c> from BOTH CommandServer and QueryServer startup.
/// </summary>
public static class Track2Extensions
{
    public static IServiceCollection AddTrack2Services(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddMemoryCache();
        services.AddSingleton<FeedChannelSnapshotCache>();
        services.Configure<AiOptions>(configuration.GetSection(AiOptions.SectionName));
        services.Configure<WebPageOptions>(configuration.GetSection(WebPageOptions.SectionName));
        services.Configure<EmojiUrlOptions>(configuration.GetSection(EmojiUrlOptions.SectionName));
        services.Configure<FeedRankingOptions>(configuration.GetSection("App:FeedRanking"));
        services.Configure<FeedQueryOptions>(configuration.GetSection("Feed"));
        services.Configure<WidgetQueryValidationOptions>(configuration.GetSection("Widgets"));

        // All Track 2 services (ChannelInputResolver, ChatOwnershipTransferService, ForumTopicService,
        // UserDefaultHistoryTtlStore, WebPageScraperService, AiTextService, InlineBotMessageStore)
        // implement ITransientDependency or ISingletonDependency and are auto-registered by
        // services.RegisterServices(); RPC handlers are auto-registered by AddMyTelegramHandlerServices().
        return services;
    }
}
