namespace MyTelegram.Messenger.Handlers.LatestLayer.Langpack;

internal static class LangPackFallbackHelper
{
    public const string DefaultLangPack = "android";

    public static string Resolve(string? requestedLangPack, DeviceType deviceType)
    {
        if (!string.IsNullOrWhiteSpace(requestedLangPack))
        {
            return requestedLangPack;
        }

        return deviceType == DeviceType.Unknown
            ? DefaultLangPack
            : deviceType.ToString().ToLowerInvariant();
    }

    public static bool CanFallbackToDefault(string? requestedLangPack, string resolvedLangPack)
    {
        return string.IsNullOrWhiteSpace(requestedLangPack) &&
               !string.Equals(resolvedLangPack, DefaultLangPack, StringComparison.OrdinalIgnoreCase);
    }
}
