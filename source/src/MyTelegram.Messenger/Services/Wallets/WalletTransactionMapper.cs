using System.Globalization;
using System.Text.Json;

namespace MyTelegram.Messenger.Services.Wallets;

internal static class WalletTransactionMapper
{
    public static IWalletTransactionPeer ToPeer(JsonElement transaction, WalletRegistryAggregate registry,
        ISet<long> userIds, ISet<long> channelIds)
    {
        if (!transaction.TryGetProperty("peer", out var peer)) return new TWalletTransactionPeerUnsupported();
        if (peer.ValueKind == JsonValueKind.String)
            return ToAddressPeer(peer.GetString(), registry, userIds);
        if (peer.ValueKind != JsonValueKind.Object) return new TWalletTransactionPeerUnsupported();

        var address = Text(peer, "address");
        var domain = Text(peer, "domain");
        switch (Text(peer, "type"))
        {
            case "address":
                return address == null ? new TWalletTransactionPeerUnsupported() :
                    new TWalletTransactionPeerAddress { Address = address, Domain = domain };
            case "user":
                if (address == null) return new TWalletTransactionPeerUnsupported();
                var userId = Number(peer, "user_id");
                if (userId is > 0) userIds.Add(userId.Value);
                else if (registry.Accounts.TryGetValue(address, out var userWallet) && userWallet.Owner > 0)
                {
                    userId = userWallet.Owner;
                    userIds.Add(userId.Value);
                }
                return userId is > 0
                    ? new TWalletTransactionPeerUser { UserId = userId.Value, Address = address, Domain = domain }
                    : new TWalletTransactionPeerAddress { Address = address, Domain = domain };
            case "channel":
                var channelId = Number(peer, "channel_id");
                if (channelId is not > 0 || address == null) return new TWalletTransactionPeerUnsupported();
                channelIds.Add(channelId.Value);
                return new TWalletTransactionPeerChannel { ChannelId = channelId.Value, Address = address, Domain = domain };
            case "telegram_gift":
                return new TWalletTransactionPeerTelegramGift { OwnProfile = Boolean(peer, "own_profile") };
            case "onchain_gift":
                return TryProperty(peer, "action", out var giftAction) && ToGiftAction(giftAction) is { } action
                    ? new TWalletTransactionPeerOnchainGift { Action = action }
                    : new TWalletTransactionPeerUnsupported();
            case "staking":
                return TryProperty(peer, "action", out var stakingAction) && ToStakingAction(stakingAction) is { } staking
                    ? new TWalletTransactionPeerStaking { Action = staking }
                    : new TWalletTransactionPeerUnsupported();
            case "onramp":
                return new TWalletTransactionPeerOnramp();
            default:
                return address == null ? new TWalletTransactionPeerUnsupported() :
                    new TWalletTransactionPeerAddress { Address = address, Domain = domain };
        }
    }

    private static IWalletTransactionPeer ToAddressPeer(string? address, WalletRegistryAggregate registry,
        ISet<long> userIds)
    {
        if (string.IsNullOrWhiteSpace(address)) return new TWalletTransactionPeerUnsupported();
        if (registry.Accounts.TryGetValue(address, out var wallet) && wallet.Owner > 0)
        {
            userIds.Add(wallet.Owner);
            return new TWalletTransactionPeerUser { UserId = wallet.Owner, Address = address };
        }

        return new TWalletTransactionPeerAddress { Address = address };
    }

    private static IWalletOnchainGiftAction? ToGiftAction(JsonElement action)
    {
        switch (Text(action, "type"))
        {
            case "buy": return new TWalletOnchainGiftActionBuy();
            case "delist": return new TWalletOnchainGiftActionDelist();
            case "change_price" when Number(action, "new_price") is { } newPrice:
                return new TWalletOnchainGiftActionChangePrice
                {
                    OldPrice = Number(action, "old_price"),
                    NewPrice = newPrice
                };
            case "offer_accept" when Text(action, "offer_address") is { } acceptAddress &&
                                      Text(action, "counterparty_address") is { } counterparty &&
                                      Number(action, "price") is { } price && Number(action, "service_fee") is { } fee:
                return new TWalletOnchainGiftActionOfferAccept
                {
                    Buyer = Boolean(action, "buyer"), OfferAddress = acceptAddress,
                    CounterpartyAddress = counterparty, Price = price, ServiceFee = fee
                };
            case "offer_cancel" when Text(action, "offer_address") is { } cancelAddress &&
                                      Number(action, "refund_amount") is { } refund:
                return new TWalletOnchainGiftActionOfferCancel
                {
                    OfferAddress = cancelAddress, CounterpartyAddress = Text(action, "counterparty_address"),
                    Price = Number(action, "price"), RefundAmount = refund, Fine = Number(action, "fine")
                };
            case "offer_create" when Text(action, "offer_address") is { } createAddress &&
                                      Number(action, "price") is { } createPrice &&
                                      Number(action, "amount") is { } amount &&
                                      Number(action, "service_fee") is { } serviceFee:
                return new TWalletOnchainGiftActionOfferCreate
                {
                    OfferAddress = createAddress, CounterpartyAddress = Text(action, "counterparty_address"),
                    Price = createPrice, Amount = amount, ServiceFee = serviceFee,
                    ExpiresAt = Integer(action, "expires_at")
                };
            case "offer_decline" when Text(action, "offer_address") is { } declineAddress &&
                                       Number(action, "refund_amount") is { } declineRefund:
                return new TWalletOnchainGiftActionOfferDecline
                {
                    OfferAddress = declineAddress, CounterpartyAddress = Text(action, "counterparty_address"),
                    Price = Number(action, "price"), RefundAmount = declineRefund
                };
            case "offer_expire" when Text(action, "offer_address") is { } expireAddress &&
                                      Number(action, "refund_amount") is { } expireRefund:
                return new TWalletOnchainGiftActionOfferExpire
                {
                    OfferAddress = expireAddress, CounterpartyAddress = Text(action, "counterparty_address"),
                    Price = Number(action, "price"), RefundAmount = expireRefund
                };
            default: return null;
        }
    }

    private static IWalletStakingAction? ToStakingAction(JsonElement action) => Text(action, "type") switch
    {
        "deposit" => new TWalletStakingActionDeposit(),
        "withdraw" => new TWalletStakingActionWithdraw(),
        "withdraw_pending" => new TWalletStakingActionWithdrawPending(),
        _ => null
    };

    public static bool Boolean(JsonElement value, string key) =>
        TryProperty(value, key, out var item) && item.ValueKind == JsonValueKind.True;

    public static string? Text(JsonElement value, string key) =>
        TryProperty(value, key, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    public static long? Number(JsonElement value, string key)
    {
        if (!TryProperty(value, key, out var item)) return null;
        if (item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out var number)) return number;
        if (item.ValueKind == JsonValueKind.String && long.TryParse(item.GetString(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    private static int? Integer(JsonElement value, string key) =>
        Number(value, key) is { } number && number is >= int.MinValue and <= int.MaxValue ? (int)number : null;

    private static bool TryProperty(JsonElement value, string key, out JsonElement property)
    {
        if (value.ValueKind == JsonValueKind.Object) return value.TryGetProperty(key, out property);
        property = default;
        return false;
    }
}
