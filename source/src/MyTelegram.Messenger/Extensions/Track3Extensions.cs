using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MyTelegram.Messenger.Options;

namespace MyTelegram.Messenger.Extensions;

/// <summary>
/// Registers standalone Track 3 <c>IOptions</c> sections (Store IAP, StarGift Upgrade, Terms of Service,
/// Help Branding, and Help Promo) without modifying shared <c>MyTelegramMessengerServerOptions</c>.
/// </summary>
public static class Track3Extensions
{
    public static IServiceCollection AddTrack3Options(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<StoreIapOptions>(configuration.GetSection(StoreIapOptions.SectionName));
        services.Configure<StarGiftUpgradeOptions>(configuration.GetSection(StarGiftUpgradeOptions.SectionName));
        services.Configure<TermsOfServiceOptions>(configuration.GetSection(TermsOfServiceOptions.SectionName));
        services.Configure<HelpBrandingOptions>(configuration.GetSection(HelpBrandingOptions.SectionName));
        services.Configure<HelpPromoOptions>(configuration.GetSection(HelpPromoOptions.SectionName));
        return services;
    }
}
