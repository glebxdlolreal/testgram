using MongoDB.Bson;

namespace MyTelegram.Messenger.Services.Giveaways;

public sealed record GiveawayLaunchResult(
    string GiveawayKey,
    long ChannelId,
    int LaunchActionMsgId,
    int LaunchMsgId,
    bool AlreadyLaunched);

/// <summary>
/// Single entry point for launching Premium/Stars giveaways (paid via card, store, or prepaid)
/// and delivering direct channel Premium gift codes in exchange for channel boosts.
/// See https://corefork.telegram.org/api/giveaways
/// </summary>
public interface IGiveawayService
{
    Task<GiveawayLaunchResult> LaunchPremiumGiveawayAsync(
        IRequestInput input,
        ValidatedPremiumGiveaway validated,
        BsonValue? prepaidDocumentId = null,
        long? prepaidGiveawayId = null,
        long? prepaidPurchasedBy = null,
        CancellationToken cancellationToken = default);

    Task<GiveawayLaunchResult> LaunchStarsGiveawayAsync(
        IRequestInput input,
        ValidatedStarsGiveaway validated,
        BsonValue? prepaidDocumentId = null,
        long? prepaidGiveawayId = null,
        long? prepaidPurchasedBy = null,
        CancellationToken cancellationToken = default);

    Task<List<string>> DeliverChannelGiftCodesAsync(
        IRequestInput input,
        long boostChannelId,
        IReadOnlyList<long> recipientUserIds,
        int months,
        string currency,
        long totalAmount,
        ITextWithEntities? message,
        CancellationToken cancellationToken = default);
}
