using System.Collections.Concurrent;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Help;

/// <summary>
/// Get name, ISO code, localized name and phone codes/patterns of all available countries
/// <para><c>See <a href="https://corefork.telegram.org/method/help.getCountriesList"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✔]
/// </remarks>
internal sealed class GetCountriesListHandler(ICountryHelper countryHelper)
    : RpcResultObjectHandler<MyTelegram.Schema.Help.RequestGetCountriesList, MyTelegram.Schema.Help.ICountriesList>
{
    private readonly ConcurrentDictionary<string, CachedCountriesList> _cache = new(StringComparer.Ordinal);

    protected override Task<ICountriesList> HandleCoreAsync(IRequestInput input, RequestGetCountriesList obj)
    {
        var langCode = NormalizeLangCode(obj.LangCode);
        var cached = _cache.GetOrAdd(langCode, BuildForLanguage);

        if (obj.Hash != 0 && obj.Hash == cached.Hash)
        {
            return Task.FromResult<ICountriesList>(new TCountriesListNotModified());
        }

        return Task.FromResult<ICountriesList>(cached.Response);
    }

    private CachedCountriesList BuildForLanguage(string langCode)
    {
        var rawCountries = countryHelper.GetAllCountryList();
        var countries = new TVector<ICountry>();

        foreach (var item in rawCountries)
        {
            var localizedName = ResolveLocalizedName(langCode, item.Iso2, item.DefaultName, item.Name);
            countries.Add(new TCountry
            {
                Hidden = item.Hidden,
                Iso2 = item.Iso2,
                DefaultName = item.DefaultName,
                Name = localizedName,
                CountryCodes =
                [
                    .. item.CountryCodes.Select(c => new TCountryCode
                    {
                        CountryCode = c.CountryCode,
                        Patterns = c.Patterns == null ? null : [.. c.Patterns],
                        Prefixes = c.Prefixes == null ? null : [.. c.Prefixes]
                    })
                ]
            });
        }

        var hash = ComputeHash(langCode, countries);
        var response = new TCountriesList
        {
            Countries = countries,
            Hash = hash
        };

        return new CachedCountriesList(hash, response);
    }

    private static string NormalizeLangCode(string? langCode)
    {
        if (string.IsNullOrWhiteSpace(langCode))
        {
            return "en";
        }

        var trimmed = langCode.Trim().ToLowerInvariant();
        var sep = trimmed.IndexOfAny(['-', '_']);
        return sep > 0 ? trimmed[..sep] : trimmed;
    }

    private static string? ResolveLocalizedName(string langCode, string iso2, string defaultName, string? existingName)
    {
        if (string.Equals(langCode, "en", StringComparison.Ordinal))
        {
            return string.Equals(existingName, defaultName, StringComparison.Ordinal) ? null : existingName;
        }

        if (LocalizedCountryNames.TryGetValue(langCode, out var map)
            && map.TryGetValue(iso2, out var translated)
            && !string.Equals(translated, defaultName, StringComparison.Ordinal))
        {
            return translated;
        }

        return existingName;
    }

    private static int ComputeHash(string langCode, TVector<ICountry> countries)
    {
        unchecked
        {
            uint hash = 2166136261u;
            MixString(ref hash, langCode);
            foreach (var c in countries.OfType<TCountry>())
            {
                hash = (hash ^ (c.Hidden ? 1u : 0u)) * 16777619u;
                MixString(ref hash, c.Iso2);
                MixString(ref hash, c.DefaultName);
                MixString(ref hash, c.Name ?? string.Empty);
                foreach (var cc in c.CountryCodes.OfType<TCountryCode>())
                {
                    MixString(ref hash, cc.CountryCode);
                }
            }

            var signed = (int)hash;
            return signed == 0 ? 1 : signed;
        }
    }

    private static void MixString(ref uint hash, string s)
    {
        unchecked
        {
            foreach (var ch in s)
            {
                hash = (hash ^ ch) * 16777619u;
            }

            hash = (hash ^ 0xFFu) * 16777619u;
        }
    }

    private sealed record CachedCountriesList(int Hash, TCountriesList Response);

    private static readonly Dictionary<string, Dictionary<string, string>> LocalizedCountryNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["ru"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["US"] = "США", ["RU"] = "Россия", ["UA"] = "Украина", ["BY"] = "Беларусь",
                ["KZ"] = "Казахстан", ["DE"] = "Германия", ["FR"] = "Франция", ["GB"] = "Великобритания",
                ["IT"] = "Италия", ["ES"] = "Испания", ["CN"] = "Китай", ["JP"] = "Япония",
                ["KR"] = "Южная Корея", ["IN"] = "Индия", ["BR"] = "Бразилия", ["CA"] = "Канада",
                ["AU"] = "Австралия", ["TR"] = "Турция", ["PL"] = "Польша", ["NL"] = "Нидерланды",
                ["SE"] = "Швеция", ["CH"] = "Швейцария", ["AE"] = "ОАЭ", ["IL"] = "Израиль",
                ["UZ"] = "Узбекистан", ["GE"] = "Грузия", ["AM"] = "Армения", ["AZ"] = "Азербайджан"
            },
            ["uk"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["US"] = "США", ["RU"] = "Росія", ["UA"] = "Україна", ["BY"] = "Білорусь",
                ["KZ"] = "Казахстан", ["DE"] = "Німеччина", ["FR"] = "Франція", ["GB"] = "Велика Британія",
                ["IT"] = "Італія", ["ES"] = "Іспанія", ["CN"] = "Китай", ["JP"] = "Японія",
                ["KR"] = "Південна Корея", ["IN"] = "Індія", ["BR"] = "Бразилія", ["CA"] = "Канада",
                ["AU"] = "Австралія", ["TR"] = "Туреччина", ["PL"] = "Польща", ["NL"] = "Нідерланди"
            },
            ["de"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["US"] = "Vereinigte Staaten", ["RU"] = "Russland", ["DE"] = "Deutschland", ["FR"] = "Frankreich",
                ["GB"] = "Vereinigtes Königreich", ["IT"] = "Italien", ["ES"] = "Spanien", ["CH"] = "Schweiz",
                ["AT"] = "Österreich", ["NL"] = "Niederlande", ["PL"] = "Polen", ["TR"] = "Türkei"
            },
            ["es"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["US"] = "Estados Unidos", ["RU"] = "Rusia", ["DE"] = "Alemania", ["FR"] = "Francia",
                ["GB"] = "Reino Unido", ["IT"] = "Italia", ["ES"] = "España", ["BR"] = "Brasil",
                ["MX"] = "México", ["JP"] = "Japón", ["CN"] = "China", ["TR"] = "Turquía"
            },
            ["fr"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["US"] = "États-Unis", ["RU"] = "Russie", ["DE"] = "Allemagne", ["GB"] = "Royaume-Uni",
                ["IT"] = "Italie", ["ES"] = "Espagne", ["BR"] = "Brésil", ["JP"] = "Japon",
                ["CN"] = "Chine", ["NL"] = "Pays-Bas", ["CH"] = "Suisse", ["TR"] = "Turquie"
            },
            ["zh"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["US"] = "美国", ["RU"] = "俄罗斯", ["DE"] = "德国", ["FR"] = "法国",
                ["GB"] = "英国", ["IT"] = "意大利", ["ES"] = "西班牙", ["CN"] = "中国",
                ["JP"] = "日本", ["KR"] = "韩国", ["IN"] = "印度", ["CA"] = "加拿大", ["AU"] = "澳大利亚"
            }
        };
}
