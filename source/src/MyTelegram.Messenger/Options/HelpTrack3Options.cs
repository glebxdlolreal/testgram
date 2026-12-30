namespace MyTelegram.Messenger.Options;

/// <summary>
/// Standalone configuration for Telegram Terms of Service (<c>help.getTermsOfServiceUpdate</c> and
/// <c>help.acceptTermsOfService</c>). Bound from section <c>App:TermsOfService</c>.
/// </summary>
public sealed class TermsOfServiceOptions
{
    public const string SectionName = "App:TermsOfService";

    public bool Enabled { get; set; } = true;
    public int TermsVersion { get; set; } = 1;
    public string TermsKey { get; set; } = "TERMS_OF_SERVICE";
    public string TermsLang { get; set; } = "en";
    public string Country { get; set; } = "US";
    public bool Popup { get; set; }
    public int? MinAgeConfirm { get; set; }
    public int CheckIntervalSeconds { get; set; } = 864_000; // 10 days
    public string? Text { get; set; }
}

/// <summary>
/// Standalone configuration for brandable/localized Help responses (<c>help.getInviteText</c>,
/// <c>help.getSupportName</c>, <c>help.getNearestDc</c>, <c>help.getDeepLinkInfo</c>,
/// <c>help.getAppUpdate</c>). Bound from section <c>App:Help</c>.
/// </summary>
public sealed class HelpBrandingOptions
{
    public const string SectionName = "App:Help";

    public string BrandName { get; set; } = "Telegram";
    public string? InviteUrl { get; set; }
    public string DefaultCountry { get; set; } = "ZZ";
    public string UpdateJsonPath { get; set; } = "/app/update.json";
    /// <summary>Local APK path mounted into the command server for MTProto document delivery.</summary>
    public string? UpdateFilePath { get; set; }
    public Dictionary<string, string>? InviteTextByLanguage { get; set; }
    public Dictionary<string, string>? SupportNameByLanguage { get; set; }
}
