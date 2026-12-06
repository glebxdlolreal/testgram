using System.Text.RegularExpressions;
using MyTelegram.Messenger.Services.ActionBar;
using Shouldly;

namespace MyTelegram.Messenger.Tests.ActionBar;

/// <summary>
/// Verifies ITU-T country-code resolution for <c>peerSettings.phone_country</c>, including TDLib's
/// strict 2-letter uppercase ISO-3166-1 alpha-2 invariant (<c>DialogActionBar</c>) and Fragment
/// anonymous numbers (<c>+888</c> -> <c>"FT"</c>).
/// </summary>
public class PhoneCountryResolverTests
{
    private static readonly Regex Iso2Regex = new("^[A-Z]{2}$", RegexOptions.Compiled);

    [Theory]
    [InlineData("79991234567", "RU")]
    [InlineData("+7 (999) 123-45-67", "RU")]
    [InlineData("77011234567", "KZ")]
    [InlineData("76011234567", "KZ")]
    [InlineData("14155552671", "US")]
    [InlineData("447911123456", "GB")]
    [InlineData("4915123456789", "DE")]
    [InlineData("380501234567", "UA")]
    [InlineData("375291234567", "BY")]
    [InlineData("88801234567", "FT")]
    [InlineData("+888 0123 4567", "FT")]
    [InlineData("971501234567", "AE")]
    [InlineData("998901234567", "UZ")]
    [InlineData("819012345678", "JP")]
    public void ResolvesExpectedIso2Code(string phone, string expectedIso2)
    {
        var iso2 = PhoneCountryResolver.ResolveIso2(phone);

        iso2.ShouldBe(expectedIso2);
        Iso2Regex.IsMatch(iso2!).ShouldBeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("9996612345")]
    [InlineData("+9996612345")]
    [InlineData("87812345678")]
    [InlineData("88112345678")]
    [InlineData("88212345678")]
    [InlineData("88312345678")]
    public void RejectsNonGeographicAndInvalidNumbers(string? phone)
    {
        PhoneCountryResolver.ResolveIso2(phone).ShouldBeNull();
    }
}
