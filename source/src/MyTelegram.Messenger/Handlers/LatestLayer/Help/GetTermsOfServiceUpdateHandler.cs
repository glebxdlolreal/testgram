using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JsonSerializer = System.Text.Json.JsonSerializer;
using MongoDB.Driver;
using MyTelegram.Messenger.Options;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Help;

/// <summary>
/// Look for updates of telegram's terms of service
/// <para><c>See <a href="https://corefork.telegram.org/method/help.getTermsOfServiceUpdate"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetTermsOfServiceUpdateHandler(
    IMongoDatabase mongoDatabase,
    IOptionsMonitor<TermsOfServiceOptions>? tosOptions = null,
    IOptionsMonitor<HelpBrandingOptions>? brandingOptions = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Help.RequestGetTermsOfServiceUpdate, MyTelegram.Schema.Help.ITermsOfServiceUpdate>
{
    protected override async Task<ITermsOfServiceUpdate> HandleCoreAsync(
        IRequestInput input,
        RequestGetTermsOfServiceUpdate obj)
    {
        var cfg = tosOptions?.CurrentValue ?? new TermsOfServiceOptions();
        var checkInterval = Math.Max(60, cfg.CheckIntervalSeconds);
        var expires = (int)DateTimeOffset.UtcNow.AddSeconds(checkInterval).ToUnixTimeSeconds();

        if (!cfg.Enabled)
        {
            return new TTermsOfServiceUpdateEmpty { Expires = expires };
        }

        var brand = brandingOptions?.CurrentValue.BrandName;
        if (string.IsNullOrWhiteSpace(brand))
        {
            brand = "Telegram";
        }

        var text = !string.IsNullOrWhiteSpace(cfg.Text)
            ? cfg.Text
            : $"By signing up for {brand}, you agree not to:\n\n- Use our service to send spam or scam users.\n- Promote violence on publicly viewable {brand} bots, groups or channels.\n- Post illegal pornographic content on publicly viewable {brand} bots, groups or channels.\n\nWe reserve the right to update these Terms of Service later.";

        var termsHash = ComputeTermsHash(cfg.TermsVersion, text);

        if (input.UserId > 0)
        {
            var collection = mongoDatabase.GetCollection<UserTermsOfServiceAcceptanceDocument>(
                AcceptTermsOfServiceHandler.CollectionName);
            var acceptance = await collection.Find(x => x.UserId == input.UserId).FirstOrDefaultAsync();
            if (acceptance != null
                && acceptance.TermsVersion >= cfg.TermsVersion
                && (string.IsNullOrEmpty(acceptance.TermsHash)
                    || string.Equals(acceptance.TermsHash, termsHash, StringComparison.OrdinalIgnoreCase)))
            {
                return new TTermsOfServiceUpdateEmpty { Expires = expires };
            }
        }

        var termsIdPayload = JsonSerializer.Serialize(new
        {
            country = string.IsNullOrWhiteSpace(cfg.Country) ? "US" : cfg.Country.Trim().ToUpperInvariant(),
            min_age = cfg.MinAgeConfirm.HasValue && cfg.MinAgeConfirm.Value > 0,
            terms_key = string.IsNullOrWhiteSpace(cfg.TermsKey) ? "TERMS_OF_SERVICE" : cfg.TermsKey,
            terms_lang = string.IsNullOrWhiteSpace(cfg.TermsLang) ? "en" : cfg.TermsLang,
            terms_version = cfg.TermsVersion,
            terms_hash = termsHash
        });

        return new TTermsOfServiceUpdate
        {
            Expires = expires,
            TermsOfService = new TTermsOfService
            {
                Popup = cfg.Popup,
                Id = new TDataJSON { Data = termsIdPayload },
                Text = text,
                Entities = [],
                MinAgeConfirm = cfg.MinAgeConfirm is > 0 ? cfg.MinAgeConfirm : null
            }
        };
    }

    internal static string ComputeTermsHash(int version, string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"v{version}:{text}"));
        return Convert.ToHexString(bytes[..16]).ToLowerInvariant();
    }
}
