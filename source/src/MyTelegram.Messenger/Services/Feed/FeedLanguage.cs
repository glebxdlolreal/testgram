namespace MyTelegram.Messenger.Services.Feed;

internal static class FeedLanguage
{
    internal static string Normalize(string value, bool target = false)
    {
        if (string.IsNullOrEmpty(value) || value.Length is < 2 or > 8 ||
            target && (value.Length != 2 || !value.All(char.IsAsciiLetter)) ||
            value.Split('-')[0].Length < 2 || value.EndsWith('-') || value.Contains("--") ||
            value.Any(c => c != '-' && !char.IsAsciiLetter(c)))
            (target ? RpcErrors.RpcErrors400.ToLangInvalid : RpcErrors.RpcErrors400.LanguageInvalid).ThrowRpcError();
        return value.ToLowerInvariant();
    }
}
