namespace MyTelegram.Domain;

public static class TelegramDeepLinkHelper
{
    public const string DefaultBaseUrl = "https://t.me";

    public static string NormalizeBaseUrl(string? joinChatDomain)
    {
        if (string.IsNullOrWhiteSpace(joinChatDomain))
        {
            return DefaultBaseUrl;
        }

        var trimmed = joinChatDomain.Trim().TrimEnd('/');
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = $"https://{trimmed}";
        }

        return trimmed;
    }

    public static string GetMeUrlPrefix(string? joinChatDomain)
    {
        return $"{NormalizeBaseUrl(joinChatDomain)}/";
    }

    public static string GetBusinessChatLink(string slug, string? joinChatDomain = null)
    {
        return $"{NormalizeBaseUrl(joinChatDomain)}/m/{slug}";
    }

    public static string GetBoostLink(string? username, long channelId, string? joinChatDomain = null)
    {
        var baseUrl = NormalizeBaseUrl(joinChatDomain);
        return !string.IsNullOrWhiteSpace(username)
            ? $"{baseUrl}/boost/{username}"
            : $"{baseUrl}/boost?c={channelId}";
    }

    public static string GetConferenceCallLink(string slug, string? joinChatDomain = null)
    {
        return $"{NormalizeBaseUrl(joinChatDomain)}/call/{slug}";
    }

    public static string GetGroupCallInviteLink(string username, string? inviteHash, bool livestream, string? joinChatDomain = null)
    {
        var baseUrl = NormalizeBaseUrl(joinChatDomain);
        var parameter = livestream ? "livestream" : "videochat";

        return string.IsNullOrWhiteSpace(inviteHash)
            ? $"{baseUrl}/{username}?{parameter}"
            : $"{baseUrl}/{username}?{parameter}={inviteHash}";
    }

    public static string GetChatlistLink(string slug, string? joinChatDomain = null)
    {
        return $"{NormalizeBaseUrl(joinChatDomain)}/addlist/{slug}";
    }

    public static string GetStoryLink(string username, int storyId, string? joinChatDomain = null)
    {
        return $"{NormalizeBaseUrl(joinChatDomain)}/{username}/s/{storyId}";
    }

    public static string GetInvoiceLink(string slug, string? joinChatDomain = null)
    {
        return $"{NormalizeBaseUrl(joinChatDomain)}/${slug}";
    }

    public static string GetBotStartLink(string username, string startParam, string? joinChatDomain = null)
    {
        return $"{NormalizeBaseUrl(joinChatDomain)}/{username}?start={startParam}";
    }
}
