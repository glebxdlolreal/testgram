namespace MyTelegram.Messenger.Services.ApiApps;

/// <summary>
/// Builds the service notification message sent from <c>777000</c> when a user requests a login
/// confirmation code on the web developer portal (<c>mytestgram.xie.su</c>), matching real Telegram's
/// exact message text and UTF-16 <see cref="IMessageEntity"/> layout.
/// </summary>
public static class WebPortalServiceNotificationBuilder
{
    public sealed record BuiltNotification(string Message, TVector<IMessageEntity> Entities);

    public static BuiltNotification BuildLoginCodeMessage(
        string? firstName,
        string code,
        string domain,
        string brandName,
        string? langCode)
    {
        var safeDomain = string.IsNullOrWhiteSpace(domain) ? "mytestgram.xie.su" : domain.Trim();
        var safeBrand = string.IsNullOrWhiteSpace(brandName) ? "Testgram" : brandName.Trim();
        var safeName = string.IsNullOrWhiteSpace(firstName) ? safeBrand : firstName.Trim();
        var isRussian = !string.IsNullOrWhiteSpace(langCode) &&
                        langCode.Trim().StartsWith("ru", StringComparison.OrdinalIgnoreCase);

        if (isRussian)
        {
            var header = "Код подтверждения для сайта.";
            var dangerSentence = $"Этот код можно использовать для удаления Вашего аккаунта в {safeBrand}.";
            var message =
                $"{header} {safeName}, для Вашего аккаунта запросили код, необходимый для авторизации на {safeDomain}. Вот он:\n" +
                $"{code}\n\n" +
                $"Не давайте этот код никому, даже если его требуют от имени команды {safeBrand}. {dangerSentence} Мы никогда не просим отправить его куда-либо.\n\n" +
                $"Если Вы не запрашивали код в процессе авторизации на {safeDomain}, проигнорируйте это сообщение.";

            var firstDomainOffset = message.IndexOf(safeDomain, StringComparison.Ordinal);
            var codeOffset = message.IndexOf(code, firstDomainOffset + safeDomain.Length, StringComparison.Ordinal);
            var nobodyOffset = message.IndexOf("никому", codeOffset + code.Length, StringComparison.Ordinal);
            var dangerOffset = message.IndexOf(dangerSentence, nobodyOffset, StringComparison.Ordinal);
            var secondDomainOffset = message.LastIndexOf(safeDomain, StringComparison.Ordinal);

            var entities = new TVector<IMessageEntity>
            {
                new TMessageEntityBold { Offset = 0, Length = header.Length },
                new TMessageEntityUrl { Offset = firstDomainOffset, Length = safeDomain.Length },
                new TMessageEntityCode { Offset = codeOffset, Length = code.Length },
                new TMessageEntityBold { Offset = nobodyOffset, Length = "никому".Length },
                new TMessageEntityBold { Offset = dangerOffset, Length = dangerSentence.Length },
                new TMessageEntityUrl { Offset = secondDomainOffset, Length = safeDomain.Length },
                new TMessageEntityBold { Offset = secondDomainOffset, Length = safeDomain.Length }
            };

            return new BuiltNotification(message, entities);
        }
        else
        {
            var header = "Web login code.";
            var dangerSentence = $"This code can be used to delete your {safeBrand} account.";
            var message =
                $"{header} Dear {safeName}, we received a request from your account to log in on {safeDomain}. This is your login code:\n" +
                $"{code}\n\n" +
                $"Do not give this code to anyone, even if they say they're from {safeBrand}! {dangerSentence} We never ask to send it anywhere.\n\n" +
                $"If you didn't request this code by trying to log in on {safeDomain}, simply ignore this message.";

            var firstDomainOffset = message.IndexOf(safeDomain, StringComparison.Ordinal);
            var codeOffset = message.IndexOf(code, firstDomainOffset + safeDomain.Length, StringComparison.Ordinal);
            var anyoneOffset = message.IndexOf("anyone", codeOffset + code.Length, StringComparison.Ordinal);
            var dangerOffset = message.IndexOf(dangerSentence, anyoneOffset, StringComparison.Ordinal);
            var secondDomainOffset = message.LastIndexOf(safeDomain, StringComparison.Ordinal);

            var entities = new TVector<IMessageEntity>
            {
                new TMessageEntityBold { Offset = 0, Length = header.Length },
                new TMessageEntityUrl { Offset = firstDomainOffset, Length = safeDomain.Length },
                new TMessageEntityCode { Offset = codeOffset, Length = code.Length },
                new TMessageEntityBold { Offset = anyoneOffset, Length = "anyone".Length },
                new TMessageEntityBold { Offset = dangerOffset, Length = dangerSentence.Length },
                new TMessageEntityUrl { Offset = secondDomainOffset, Length = safeDomain.Length },
                new TMessageEntityBold { Offset = secondDomainOffset, Length = safeDomain.Length }
            };

            return new BuiltNotification(message, entities);
        }
    }
}
