using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services.Localization;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Help;

/// <summary>
/// Get localized name of the telegram support user
/// <para><c>See <a href="https://corefork.telegram.org/method/help.getSupportName"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetSupportNameHandler(
    IUserLanguageResolver userLanguageResolver,
    IOptionsMonitor<HelpBrandingOptions>? brandingOptions = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Help.RequestGetSupportName, MyTelegram.Schema.Help.ISupportName>
{
    protected override async Task<MyTelegram.Schema.Help.ISupportName> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Help.RequestGetSupportName obj)
    {
        var language = input.UserId > 0
            ? await userLanguageResolver.GetLanguageAsync(input.UserId)
            : ServerLanguage.Default;

        var branding = brandingOptions?.CurrentValue;
        var brand = !string.IsNullOrWhiteSpace(branding?.BrandName) ? branding.BrandName.Trim() : "Telegram";

        if (branding?.SupportNameByLanguage != null
            && branding.SupportNameByLanguage.TryGetValue(language, out var custom)
            && !string.IsNullOrWhiteSpace(custom))
        {
            return new TSupportName { Name = custom };
        }

        var name = language switch
        {
            ServerLanguage.Russian => $"Поддержка {brand}",
            ServerLanguage.Ukrainian => $"Підтримка {brand}",
            "es" => $"Soporte de {brand}",
            "de" => $"{brand}-Support",
            "fr" => $"Support {brand}",
            "pt" => $"Suporte do {brand}",
            "it" => $"Supporto {brand}",
            "tr" => $"{brand} Destek",
            "zh" => $"{brand} 客服支持",
            _ => $"{brand} Support"
        };

        return new TSupportName { Name = name };
    }
}
