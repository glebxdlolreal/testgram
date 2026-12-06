using MyTelegram.Messenger.Options;
using MyTelegram.Messenger.Services.Payments;

namespace MyTelegram.Messenger.Services.Giveaways;

public sealed record ValidatedPremiumGiveaway(
    IChannelReadModel BoostChannel,
    List<long> AdditionalChannelIds,
    List<string> CountriesIso2,
    int UntilDate,
    bool OnlyNewSubscribers,
    bool WinnersAreVisible,
    string? PrizeDescription,
    long RandomId,
    int Winners,
    int Months,
    string Currency,
    long Amount);

public sealed record ValidatedStarsGiveaway(
    IChannelReadModel BoostChannel,
    List<long> AdditionalChannelIds,
    List<string> CountriesIso2,
    int UntilDate,
    bool OnlyNewSubscribers,
    bool WinnersAreVisible,
    string? PrizeDescription,
    long RandomId,
    int Winners,
    long Stars,
    long PerUserStars,
    int YearlyBoosts,
    string Currency,
    long Amount);

public sealed record ValidatedPremiumGiftCode(
    List<long> RecipientUserIds,
    IChannelReadModel? BoostChannel,
    ITextWithEntities? Message,
    string Currency,
    long Amount);

public interface IGiveawayValidator
{
    Task<IChannelReadModel> ValidateBoostChannelAdminAsync(IRequestInput input, IInputPeer boostPeer, bool throwChatAdminRequired = false);

    Task<ValidatedPremiumGiveaway> ValidatePremiumGiveawayAsync(
        IRequestInput input,
        TInputStorePaymentPremiumGiveaway purpose,
        int winners,
        int months,
        bool requireCatalogOption = true,
        bool throwChatAdminRequired = false);

    Task<ValidatedStarsGiveaway> ValidateStarsGiveawayAsync(
        IRequestInput input,
        TInputStorePaymentStarsGiveaway purpose,
        bool requireCatalogOption = true,
        bool throwChatAdminRequired = false);

    Task<ValidatedPremiumGiftCode> ValidatePremiumGiftCodeAsync(
        IRequestInput input,
        TInputStorePaymentPremiumGiftCode purpose);
}

/// <summary>
/// Central parameter and permission validator for giveaway creation, prepaid launches, store checks,
/// and direct channel gift codes.
/// See https://corefork.telegram.org/api/giveaways and TDLib <c>GiveawayParameters.cpp</c>.
/// </summary>
public sealed class GiveawayValidator(
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IQueryProcessor queryProcessor,
    IAppConfigHelper appConfigHelper,
    ICountryHelper countryHelper,
    IOptions<PremiumOptions> premiumOptions) : IGiveawayValidator, ITransientDependency
{
    public const int MaxPrizeDescriptionLength = 128;
    public const int DefaultMaxAddPeers = 10;
    public const int DefaultMaxCountries = 10;
    public const int DefaultMaxPeriodSeconds = 2678400; // 31 days

    public static bool CanManageChannelGiveaway(IChannelReadModel channel, long userId)
    {
        if (channel.CreatorId == userId)
        {
            return true;
        }

        var admin = channel.AdminList.FirstOrDefault(a => a.UserId == userId);
        if (admin == null)
        {
            return false;
        }

        // Matches TDLib GiveawayParameters.cpp: broadcast channels require post_messages;
        // supergroups allow any administrator.
        return channel.Broadcast ? admin.AdminRights.PostMessages : true;
    }

    public async Task<IChannelReadModel> ValidateBoostChannelAdminAsync(IRequestInput input, IInputPeer boostPeer,
        bool throwChatAdminRequired = false)
    {
        if (boostPeer == null)
        {
            RpcErrors.RpcErrors400.BoostPeerInvalid.ThrowRpcError();
        }

        await accessHashHelper2.CheckAccessHashAsync(input, boostPeer!);
        var peer = peerHelper.GetPeer(boostPeer!, input.UserId);
        if (peer == null || peer.PeerType != PeerType.Channel)
        {
            RpcErrors.RpcErrors400.BoostPeerInvalid.ThrowRpcError();
        }

        var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(peer!.PeerId));
        if (channel == null || channel.IsDeleted || channel.IsMonoforum)
        {
            RpcErrors.RpcErrors400.BoostPeerInvalid.ThrowRpcError();
        }

        if (!CanManageChannelGiveaway(channel!, input.UserId))
        {
            if (throwChatAdminRequired)
            {
                RpcErrors.RpcErrors400.ChatAdminRequired.ThrowRpcError();
            }
            else
            {
                RpcErrors.RpcErrors400.BoostPeerInvalid.ThrowRpcError();
            }
        }

        return channel!;
    }

    public async Task<ValidatedPremiumGiveaway> ValidatePremiumGiveawayAsync(
        IRequestInput input,
        TInputStorePaymentPremiumGiveaway purpose,
        int winners,
        int months,
        bool requireCatalogOption = true,
        bool throwChatAdminRequired = false)
    {
        var channel = await ValidateBoostChannelAdminAsync(input, purpose.BoostPeer, throwChatAdminRequired);
        var additionalChannels = await ValidateAdditionalPeersAsync(input, channel.ChannelId, purpose.AdditionalPeers);
        var countries = ValidateCountries(purpose.CountriesIso2);
        ValidateUntilDate(purpose.UntilDate);
        var prizeDescription = NormalizeAndValidatePrizeDescription(purpose.PrizeDescription);

        if (winners <= 0 || months <= 0)
        {
            RpcErrors.RpcErrors400.OptionInvalid.ThrowRpcError();
        }

        if (requireCatalogOption)
        {
            var giftPeriod = premiumOptions.Value.FindGift(months);
            if (giftPeriod == null || premiumOptions.Value.GiftPrice(months, winners) <= 0)
            {
                RpcErrors.RpcErrors400.OptionInvalid.ThrowRpcError();
            }

            if (winners > 10 && !PremiumOptions.GiveawayExtraQuantities.Contains(winners))
            {
                RpcErrors.RpcErrors400.OptionInvalid.ThrowRpcError();
            }
        }

        return new ValidatedPremiumGiveaway(
            BoostChannel: channel,
            AdditionalChannelIds: additionalChannels,
            CountriesIso2: countries,
            UntilDate: purpose.UntilDate,
            OnlyNewSubscribers: purpose.OnlyNewSubscribers,
            WinnersAreVisible: purpose.WinnersAreVisible,
            PrizeDescription: prizeDescription,
            RandomId: purpose.RandomId,
            Winners: winners,
            Months: months,
            Currency: purpose.Currency ?? string.Empty,
            Amount: purpose.Amount);
    }

    public async Task<ValidatedStarsGiveaway> ValidateStarsGiveawayAsync(
        IRequestInput input,
        TInputStorePaymentStarsGiveaway purpose,
        bool requireCatalogOption = true,
        bool throwChatAdminRequired = false)
    {
        var channel = await ValidateBoostChannelAdminAsync(input, purpose.BoostPeer, throwChatAdminRequired);
        var additionalChannels = await ValidateAdditionalPeersAsync(input, channel.ChannelId, purpose.AdditionalPeers);
        var countries = ValidateCountries(purpose.CountriesIso2);
        ValidateUntilDate(purpose.UntilDate);
        var prizeDescription = NormalizeAndValidatePrizeDescription(purpose.PrizeDescription);

        if (purpose.Stars <= 0)
        {
            RpcErrors.RpcErrors400.GiftStarsInvalid.ThrowRpcError();
        }

        if (purpose.Users <= 0)
        {
            RpcErrors.RpcErrors400.OptionInvalid.ThrowRpcError();
        }

        var offer = StarsCatalog.FindGiveaway(purpose.Stars);
        if (requireCatalogOption)
        {
            if (offer == null)
            {
                RpcErrors.RpcErrors400.GiftStarsInvalid.ThrowRpcError();
            }

            if (!offer!.Winners.Any(w => w.Users == purpose.Users))
            {
                RpcErrors.RpcErrors400.OptionInvalid.ThrowRpcError();
            }
        }

        var perUserStars = GiveawayDocumentReader.ComputePerUserStars(purpose.Stars, purpose.Users);
        var yearlyBoosts = offer?.YearlyBoosts ?? Math.Max(1, (int)(purpose.Stars / 500));

        return new ValidatedStarsGiveaway(
            BoostChannel: channel,
            AdditionalChannelIds: additionalChannels,
            CountriesIso2: countries,
            UntilDate: purpose.UntilDate,
            OnlyNewSubscribers: purpose.OnlyNewSubscribers,
            WinnersAreVisible: purpose.WinnersAreVisible,
            PrizeDescription: prizeDescription,
            RandomId: purpose.RandomId,
            Winners: purpose.Users,
            Stars: purpose.Stars,
            PerUserStars: perUserStars,
            YearlyBoosts: yearlyBoosts,
            Currency: purpose.Currency ?? string.Empty,
            Amount: purpose.Amount);
    }

    public async Task<ValidatedPremiumGiftCode> ValidatePremiumGiftCodeAsync(
        IRequestInput input,
        TInputStorePaymentPremiumGiftCode purpose)
    {
        var maxUsers = appConfigHelper.GetInt32Value("giveaway_add_peers_max", DefaultMaxAddPeers);
        if (purpose.Users == null || purpose.Users.Count == 0)
        {
            RpcErrors.RpcErrors400.UsersTooFew.ThrowRpcError();
        }

        if (purpose.Users!.Count > maxUsers)
        {
            RpcErrors.RpcErrors400.UsersTooMuch.ThrowRpcError();
        }

        var maxMsgLen = appConfigHelper.GetInt32Value("stargifts_message_length_max", 128);
        if (purpose.Message != null && purpose.Message.Text?.Length > maxMsgLen)
        {
            RpcErrors.RpcErrors400.MessageTooLong.ThrowRpcError();
        }

        IChannelReadModel? boostChannel = null;
        if (purpose.BoostPeer != null)
        {
            boostChannel = await ValidateBoostChannelAdminAsync(input, purpose.BoostPeer, throwChatAdminRequired: false);
        }

        var recipientIds = new List<long>(purpose.Users.Count);
        var seen = new HashSet<long>();
        foreach (var inputUser in purpose.Users)
        {
            await accessHashHelper2.CheckAccessHashAsync(input, inputUser);
            var peer = peerHelper.GetPeer(inputUser, input.UserId);
            if (peer == null || peer.PeerType != PeerType.User || peer.PeerId <= 0)
            {
                RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
            }

            if (!seen.Add(peer!.PeerId))
            {
                continue;
            }

            var user = await queryProcessor.ProcessAsync(new GetUserByIdQuery(peer.PeerId));
            if (user == null || user.IsDeleted == true || user.Bot || PeerKindHelper.IsSystemUserId(peer.PeerId))
            {
                RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
            }

            // Direct personal gifts (without boost_peer) respect recipient's DisallowPremiumGifts privacy setting.
            if (boostChannel == null && peer.PeerId != input.UserId)
            {
                var privacy = await queryProcessor.ProcessAsync(new GetGlobalPrivacySettingsQuery(peer.PeerId));
                if (privacy?.DisallowPremiumGifts == true)
                {
                    RpcErrors.RpcErrors403.UserPrivacyRestricted.ThrowRpcError();
                }
            }

            recipientIds.Add(peer.PeerId);
        }

        if (recipientIds.Count == 0)
        {
            RpcErrors.RpcErrors400.UsersTooFew.ThrowRpcError();
        }

        return new ValidatedPremiumGiftCode(
            RecipientUserIds: recipientIds,
            BoostChannel: boostChannel,
            Message: purpose.Message,
            Currency: purpose.Currency ?? string.Empty,
            Amount: purpose.Amount);
    }

    private async Task<List<long>> ValidateAdditionalPeersAsync(IRequestInput input, long boostChannelId,
        TVector<IInputPeer>? additionalPeers)
    {
        if (additionalPeers == null || additionalPeers.Count == 0)
        {
            return [];
        }

        var maxAddPeers = appConfigHelper.GetInt32Value("giveaway_add_peers_max", DefaultMaxAddPeers);
        if (additionalPeers.Count > maxAddPeers)
        {
            RpcErrors.RpcErrors400.ChannelsTooMuch.ThrowRpcError();
        }

        var result = new List<long>(additionalPeers.Count);
        var seen = new HashSet<long> { boostChannelId };

        foreach (var inputPeer in additionalPeers)
        {
            await accessHashHelper2.CheckAccessHashAsync(input, inputPeer);
            var peer = peerHelper.GetPeer(inputPeer, input.UserId);
            if (peer == null || peer.PeerType != PeerType.Channel)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }

            if (!seen.Add(peer!.PeerId))
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }

            var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(peer.PeerId));
            if (channel == null || channel.IsDeleted || channel.IsMonoforum)
            {
                RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            }

            result.Add(peer.PeerId);
        }

        return result;
    }

    private List<string> ValidateCountries(TVector<string>? countriesIso2)
    {
        if (countriesIso2 == null || countriesIso2.Count == 0)
        {
            return [];
        }

        var maxCountries = appConfigHelper.GetInt32Value("giveaway_countries_max", DefaultMaxCountries);
        if (countriesIso2.Count > maxCountries)
        {
            GiveawayExtraRpcErrors.CountriesTooMuch.ThrowRpcError();
        }

        var validCodes = countryHelper.GetAllCountryList()
            .Select(c => c.Iso2.ToUpperInvariant())
            .ToHashSet(StringComparer.Ordinal);

        var result = new List<string>(countriesIso2.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var raw in countriesIso2)
        {
            var code = raw?.Trim().ToUpperInvariant() ?? string.Empty;
            if (code.Length != 2 || !validCodes.Contains(code))
            {
                GiveawayExtraRpcErrors.CountryInvalid.ThrowRpcError();
            }

            if (seen.Add(code))
            {
                result.Add(code);
            }
        }

        return result;
    }

    private void ValidateUntilDate(int untilDate)
    {
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var maxPeriod = appConfigHelper.GetInt32Value("giveaway_period_max", DefaultMaxPeriodSeconds);
        if (untilDate <= now || untilDate > now + maxPeriod)
        {
            RpcErrors.RpcErrors400.UntilDateInvalid.ThrowRpcError();
        }
    }

    private static string? NormalizeAndValidatePrizeDescription(string? description)
    {
        if (description == null)
        {
            return null;
        }

        var trimmed = description.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (trimmed.Length > MaxPrizeDescriptionLength)
        {
            GiveawayExtraRpcErrors.PrizeDescriptionInvalid.ThrowRpcError();
        }

        return trimmed;
    }
}
