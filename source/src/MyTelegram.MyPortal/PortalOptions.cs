namespace MyTelegram.MyPortal;

public sealed class PortalOptions
{
    public const string SectionName = "Portal";

    public string PublicDomain { get; set; } = "mytestgram.xie.su";
    public string BrandName { get; set; } = "Testgram";
    public string CoreTitle { get; set; } = "Testgram Core";
    public string MainSiteUrl { get; set; } = "https://testgram.xie.su";
    public string DocsUrl { get; set; } = "https://corefork.telegram.org/api";
    public string TdlibUrl { get; set; } = "https://corefork.telegram.org/tdlib";
    public string TermsUrl { get; set; } = "https://corefork.telegram.org/api/terms";
    public string ObtainingApiIdUrl { get; set; } = "https://corefork.telegram.org/api/obtaining_api_id";
    public string DatacenterUrl { get; set; } = "https://corefork.telegram.org/api/datacenter";
    public string FaqLoginUrl { get; set; } = "https://testgram.xie.su/faq#login-and-sms";
    public string FaqChangePhoneUrl { get; set; } = "https://testgram.xie.su/faq#q-how-do-i-change-my-phone-number";
    public string FaqSpamUrl { get; set; } = "https://testgram.xie.su/faq_spam";

    public string SessionCookieName { get; set; } = "stel_token";
    public int SessionTtlDays { get; set; } = 30;
    public int CodeTtlSeconds { get; set; } = 600;
    public int MaxCodeVerifyAttempts { get; set; } = 5;
    public int SendCodeRateLimitPer15Min { get; set; } = 8;
    public int CommandTimeoutMs { get; set; } = 5000;
    public bool SecureCookies { get; set; } = true;

    public string EncryptionKeyBase64 { get; set; } = string.Empty;
    public string ServerPublicKeyPem { get; set; } = string.Empty;
    public string ServerPublicKeyPemPath { get; set; } = string.Empty;

    public List<MtprotoServerOption> MtprotoServers { get; set; } = [];
}

public sealed class MtprotoServerOption
{
    public string Name { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public string DcLabel { get; set; } = "DC 2";
    public string Protocol { get; set; } = "MTProto 2.0";
    public bool OpenByDefault { get; set; }
    public string? PublicKeyPem { get; set; }
}
