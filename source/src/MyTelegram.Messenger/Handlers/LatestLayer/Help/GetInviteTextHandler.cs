using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services.Localization;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Help;

/// <summary>
/// Returns localized text of a text message with an invitation.
/// <para><c>See <a href="https://corefork.telegram.org/method/help.getInviteText"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetInviteTextHandler(
    IUserLanguageResolver userLanguageResolver,
    IOptionsMonitor<HelpBrandingOptions>? brandingOptions = null,
    IOptionsMonitor<MyTelegramMessengerServerOptions>? serverOptions = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Help.RequestGetInviteText, MyTelegram.Schema.Help.IInviteText>
{
    protected override async Task<IInviteText> HandleCoreAsync(IRequestInput input, RequestGetInviteText obj)
    {
        var language = input.UserId > 0
            ? await userLanguageResolver.GetLanguageAsync(input.UserId)
            : ServerLanguage.Default;

        var branding = brandingOptions?.CurrentValue;
        var brand = !string.IsNullOrWhiteSpace(branding?.BrandName) ? branding.BrandName.Trim() : "Telegram";
        var inviteUrl = ResolveInviteUrl(branding?.InviteUrl, serverOptions?.CurrentValue.JoinChatDomain);

        if (branding?.InviteTextByLanguage != null
            && branding.InviteTextByLanguage.TryGetValue(language, out var custom)
            && !string.IsNullOrWhiteSpace(custom))
        {
            return new TInviteText { Message = custom };
        }

        var message = language switch
        {
            ServerLanguage.Russian => $"Привет! Переходи на {brand}: {inviteUrl}",
            ServerLanguage.Ukrainian => $"Привіт! Переходь на {brand}: {inviteUrl}",
            "es" => $"¡Hola! Cambiémonos a {brand}: {inviteUrl}",
            "de" => $"Hey, lass uns zu {brand} wechseln: {inviteUrl}",
            "fr" => $"Salut ! Rejoins-moi sur {brand} : {inviteUrl}",
            "pt" => $"Ei, vamos mudar para o {brand}: {inviteUrl}",
            "it" => $"Ehi, passiamo a {brand}: {inviteUrl}",
            "tr" => $"Selam, {brand} kullanmaya başlayalım: {inviteUrl}",
            "zh" => $"嗨，一起来用 {brand} 吧：{inviteUrl}",
            _ => $"Hey, let's switch to {brand}: {inviteUrl}"
        };

        return new TInviteText { Message = message };
    }

    private static string ResolveInviteUrl(string? configuredUrl, string? joinChatDomain)
    {
        if (!string.IsNullOrWhiteSpace(configuredUrl))
        {
            return configuredUrl.Trim();
        }

        if (!string.IsNullOrWhiteSpace(joinChatDomain))
        {
            var trimmed = joinChatDomain.Trim().TrimEnd('/');
            return trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                   || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? trimmed
                : $"https://{trimmed}";
        }

        return "https://telegram.org/dl";
    }
}
