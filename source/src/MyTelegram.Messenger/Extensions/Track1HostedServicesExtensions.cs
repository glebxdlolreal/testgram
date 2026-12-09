using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services.Auth;

namespace MyTelegram.Messenger.Extensions;

/// <summary>
/// Standalone DI and hosted-service registration helpers for Track 1 (Auth, 2FA, Sessions &amp; Account).
/// Wire <see cref="AddTrack1AuthOptions"/> in both CommandServer and QueryServer <c>Program.cs</c>,
/// and <see cref="AddTrack1CommandServerHostedServices"/> in CommandServer <c>Program.cs</c>.
/// </summary>
public static class Track1HostedServicesExtensions
{
    public static IServiceCollection AddTrack1AuthOptions(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<OAuthOptions>(configuration.GetSection(OAuthOptions.SectionName));
        services.Configure<SessionFreshnessOptions>(configuration.GetSection(SessionFreshnessOptions.SectionName));
        return services;
    }

    public static IServiceCollection AddTrack1CommandServerHostedServices(
        this IServiceCollection services)
    {
        services.AddHostedService<SessionExpiryBackgroundService>();
        return services;
    }
}
