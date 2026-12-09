using System.Globalization;
using MyTelegram.Converters.Services.Interfaces;
using MyTelegram.Messenger.Options;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Help;

/// <summary>
/// Returns info on data center nearest to the user.
/// <para><c>See <a href="https://corefork.telegram.org/method/help.getNearestDc"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class GetNearestDcHandler(
    IOptions<MyTelegramMessengerServerOptions> options,
    ISessionLocationResolver sessionLocationResolver,
    ICountryHelper? countryHelper = null,
    IOptionsMonitor<HelpBrandingOptions>? brandingOptions = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Help.RequestGetNearestDc, MyTelegram.Schema.INearestDc>
{
    private static readonly Lazy<Dictionary<string, string>> RegionNameToIso2 = new(BuildRegionNameMap);

    protected override Task<INearestDc> HandleCoreAsync(IRequestInput input, RequestGetNearestDc obj)
    {
        var countryIso2 = ResolveCountryIso2(input.ClientIp);

        INearestDc r = new TNearestDc
        {
            Country = countryIso2,
            NearestDc = options.Value.ThisDcId,
            ThisDc = options.Value.ThisDcId
        };
        return Task.FromResult(r);
    }

    private string ResolveCountryIso2(string? clientIp)
    {
        if (!string.IsNullOrWhiteSpace(clientIp))
        {
            var location = sessionLocationResolver.Resolve(new ClientIpDeviceReadModel(clientIp.Trim()));
            var mapped = MapCountryToIso2(location.Country);
            if (!string.IsNullOrEmpty(mapped))
            {
                return mapped;
            }
        }

        var fallback = brandingOptions?.CurrentValue.DefaultCountry?.Trim().ToUpperInvariant();
        return IsIso2Code(fallback) ? fallback! : "ZZ";
    }

    private string? MapCountryToIso2(string? country)
    {
        if (string.IsNullOrWhiteSpace(country))
        {
            return null;
        }

        var trimmed = country.Trim();
        if (trimmed.Equals("Local Network", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (IsIso2Code(trimmed))
        {
            var upper = trimmed.ToUpperInvariant();
            if (upper is not ("XX" or "T1" or "A1" or "A2" or "O1" or "AP"))
            {
                return upper;
            }
        }

        if (RegionNameToIso2.Value.TryGetValue(trimmed, out var iso2))
        {
            return iso2;
        }

        if (countryHelper != null)
        {
            var match = countryHelper.GetAllCountryList()
                .FirstOrDefault(c =>
                    string.Equals(c.DefaultName, trimmed, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(c.Name) && string.Equals(c.Name, trimmed, StringComparison.OrdinalIgnoreCase)));
            if (match != null && IsIso2Code(match.Iso2))
            {
                return match.Iso2.ToUpperInvariant();
            }
        }

        return null;
    }

    private static bool IsIso2Code(string? value) =>
        value is { Length: 2 } && char.IsAsciiLetter(value[0]) && char.IsAsciiLetter(value[1]);

    private static Dictionary<string, string> BuildRegionNameMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["United States"] = "US", ["United States of America"] = "US", ["USA"] = "US",
            ["United Kingdom"] = "GB", ["Great Britain"] = "GB",
            ["Germany"] = "DE", ["France"] = "FR", ["Italy"] = "IT", ["Spain"] = "ES",
            ["Netherlands"] = "NL", ["Switzerland"] = "CH", ["Austria"] = "AT", ["Belgium"] = "BE",
            ["Sweden"] = "SE", ["Norway"] = "NO", ["Finland"] = "FI", ["Denmark"] = "DK",
            ["Poland"] = "PL", ["Czechia"] = "CZ", ["Czech Republic"] = "CZ", ["Portugal"] = "PT",
            ["Ireland"] = "IE", ["Greece"] = "GR", ["Romania"] = "RO", ["Hungary"] = "HU",
            ["Russia"] = "RU", ["Russian Federation"] = "RU", ["Ukraine"] = "UA", ["Belarus"] = "BY",
            ["Kazakhstan"] = "KZ", ["Uzbekistan"] = "UZ", ["Georgia"] = "GE", ["Armenia"] = "AM",
            ["Turkey"] = "TR", ["Türkiye"] = "TR", ["Israel"] = "IL", ["United Arab Emirates"] = "AE",
            ["Saudi Arabia"] = "SA", ["India"] = "IN", ["China"] = "CN", ["Japan"] = "JP",
            ["South Korea"] = "KR", ["Korea"] = "KR", ["Singapore"] = "SG", ["Indonesia"] = "ID",
            ["Vietnam"] = "VN", ["Thailand"] = "TH", ["Philippines"] = "PH", ["Malaysia"] = "MY",
            ["Australia"] = "AU", ["New Zealand"] = "NZ", ["Canada"] = "CA", ["Mexico"] = "MX",
            ["Brazil"] = "BR", ["Argentina"] = "AR", ["Colombia"] = "CO", ["Chile"] = "CL",
            ["South Africa"] = "ZA", ["Egypt"] = "EG", ["Nigeria"] = "NG", ["Iran"] = "IR"
        };
        foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
        {
            try
            {
                var region = new RegionInfo(culture.Name);
                if (IsIso2Code(region.TwoLetterISORegionName))
                {
                    map.TryAdd(region.EnglishName, region.TwoLetterISORegionName.ToUpperInvariant());
                    map.TryAdd(region.DisplayName, region.TwoLetterISORegionName.ToUpperInvariant());
                    map.TryAdd(region.NativeName, region.TwoLetterISORegionName.ToUpperInvariant());
                }
            }
            catch
            {
                // Skip cultures without a valid RegionInfo
            }
        }

        return map;
    }

    private sealed class ClientIpDeviceReadModel(string ip) : IDeviceReadModel
    {
        public int ApiId => 0;
        public string AppName => string.Empty;
        public string AppVersion => string.Empty;
        public int DateActive => 0;
        public int DateCreated => 0;
        public string DeviceModel => string.Empty;
        public long Hash => 0;
        public string Id => string.Empty;
        public string Ip => ip;
        public bool IsActive => true;
        public string LangCode => string.Empty;
        public string LangPack => string.Empty;
        public int Layer => 0;
        public bool OfficialApp => false;
        public bool PasswordPending => false;
        public long PermAuthKeyId => 0;
        public string Platform => string.Empty;
        public string SystemLangCode => string.Empty;
        public string SystemVersion => string.Empty;
        public long TempAuthKeyId => 0;
        public long UserId => 0;
        public Dictionary<string, string>? Parameters => null;
        public long? Version => null;
    }
}
