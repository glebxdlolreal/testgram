using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MyTelegram.Messenger.Extensions;

/// <summary>
/// Standalone DI and options registration helper for Track 2 services
/// (Channels, Ownership Transfer, Legacy Basic Groups, Forums, History TTL,
/// WebPage Previews, AI Compose/Summarize, and Inline Bot Message Editing).
/// Call <c>services.AddTrack2Services(ctx.Configuration)</c> from CommandServer and QueryServer startup.
/// </summary>
public static class Track2Extensions
{
    public static IServiceCollection AddTrack2Services(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // Most Track 2 services implement ITransientDependency / ISingletonDependency
        // and are automatically registered by services.RegisterServices().
        // Standalone IOptions and HttpClient registrations for Track 2 features
        // (WebPages, AI via sosun.xie.su, EmojiUrl) are wired here as helpers land.
        return services;
    }
}
