using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Schema.Premium;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Premium;

/// <summary>
/// Apply one or more <a href="https://corefork.telegram.org/api/boost">boosts »</a> to a peer.
/// Possible errors
/// Code Type Description
/// 400 BOOSTS_EMPTY No boost slots were specified or available.
/// 400 BOOST_NOT_MODIFIED You are already boosting this channel with the same slots.
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHANNEL_PRIVATE You haven't joined this channel/supergroup.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// 400 PREMIUM_ACCOUNT_REQUIRED A Telegram Premium subscription is required.
/// 400 SLOTS_EMPTY The specified slot list is empty or contains invalid slots.
/// 420 FLOOD_WAIT_%d Wait %d seconds before reassigning this boost slot.
/// <para><c>See <a href="https://corefork.telegram.org/method/premium.applyBoost"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ApplyBoostHandler(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IBoostService boostService,
    IBoostAnnouncementService boostAnnouncementService,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options,
    ILogger<ApplyBoostHandler> logger)
    : RpcResultObjectHandler<RequestApplyBoost, IMyBoosts>
{
    protected override async Task<IMyBoosts> HandleCoreAsync(IRequestInput input, RequestApplyBoost obj)
    {
        await accessHashHelper2.CheckAccessHashAsync(input, obj.Peer);

        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null || peer.PeerType != PeerType.Channel)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var channelId = peer!.PeerId;
        var channel = await channelAppService.GetAsync((long?)channelId);
        if (channel == null || channel.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        }

        if (channel!.IsMonoforum)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        }

        var hasPublicUsername = !string.IsNullOrEmpty(channel.UserName) ||
                                channel.Usernames?.Any(u => u.Active) == true;
        if (!hasPublicUsername && !await channelAppService.IsChannelMemberAsync(input.UserId, channelId))
        {
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }

        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await boostService.EnsureSubscriptionSlotsAsync(input.UserId);
        var activeSlots = await boostService.GetUserActiveSlotsAsync(input.UserId, now);

        var user = await userAppService.GetAsync((long?)input.UserId);
        if (activeSlots.Count == 0 && user is not { Premium: true })
        {
            RpcErrors.RpcErrors400.PremiumAccountRequired.ThrowRpcError();
        }

        if (activeSlots.Count == 0)
        {
            RpcErrors.RpcErrors400.BoostsEmpty.ThrowRpcError();
        }

        List<ParsedBoostDocument> targetSlots;
        if (obj.Slots != null)
        {
            if (obj.Slots.Count == 0)
            {
                RpcErrors.RpcErrors400.SlotsEmpty.ThrowRpcError();
            }

            var slotMap = activeSlots.ToDictionary(s => s.Slot);
            targetSlots = [];
            foreach (var requestedSlot in obj.Slots.Distinct())
            {
                if (!slotMap.TryGetValue(requestedSlot, out var ownedSlot))
                {
                    RpcErrors.RpcErrors400.SlotsEmpty.ThrowRpcError();
                    return null!;
                }

                targetSlots.Add(ownedSlot);
            }
        }
        else
        {
            var freeSlot = activeSlots.FirstOrDefault(s => s.ChannelId == 0);
            if (freeSlot == null)
            {
                RpcErrors.RpcErrors400.BoostsEmpty.ThrowRpcError();
                return null!;
            }

            targetSlots = [freeSlot];
        }

        if (targetSlots.All(s => s.ChannelId == channelId))
        {
            RpcErrors.RpcErrors400.BoostNotModified.ThrowRpcError();
        }

        var slotsToApply = targetSlots.Where(s => s.ChannelId != channelId).ToList();

        // Enforce reassignment cooldown on any occupied slot being moved from another channel.
        foreach (var slot in slotsToApply)
        {
            if (slot.ChannelId > 0 && slot.CooldownUntilDate is > 0 && slot.CooldownUntilDate.Value > now)
            {
                var waitSeconds = slot.CooldownUntilDate.Value - now;
                RpcErrors.RpcErrors420.FloodWaitX.ThrowRpcError(waitSeconds);
            }
        }

        var cooldownSeconds = Math.Max(0, options.CurrentValue.Boosts.CooldownSeconds);
        var cooldownUntil = cooldownSeconds > 0 ? now + cooldownSeconds : 0;

        var collection = mongoDatabase.GetCollection<BsonDocument>(BoostSlotHelper.CollectionName);
        var affectedOldChannels = new HashSet<long>();
        var removedBoosts = new List<(long OldChannelId, ParsedBoostDocument OldSlot)>();
        var appliedBoosts = new List<ParsedBoostDocument>();

        foreach (var slot in slotsToApply)
        {
            if (slot.ChannelId > 0)
            {
                affectedOldChannels.Add(slot.ChannelId);
                removedBoosts.Add((slot.ChannelId, slot));
            }

            // Preserve the slot's real Expires timestamp — moving a boost never extends its term.
            await collection.UpdateOneAsync(
                Builders<BsonDocument>.Filter.Eq("_id", slot.RawId),
                Builders<BsonDocument>.Update
                    .Set("ChannelId", channelId)
                    .Set("Date", now)
                    .Set("CooldownUntilDate", cooldownUntil)
                    .Set("IsSlot", true)
                    .Set("ExpiryNotified", false));

            appliedBoosts.Add(slot with
            {
                ChannelId = channelId,
                Date = now,
                CooldownUntilDate = cooldownUntil > 0 ? cooldownUntil : null,
                IsSlot = true,
                ExpiryNotified = false
            });
        }

        logger.LogInformation("User {UserId} applied {Count} boosts to channel {ChannelId}",
            input.UserId, slotsToApply.Count, channelId);

        await boostService.SyncChannelBoostLevelAsync(channelId);
        foreach (var oldChannelId in affectedOldChannels)
        {
            await boostService.SyncChannelBoostLevelAsync(oldChannelId);
        }

        foreach (var (oldChannelId, oldSlot) in removedBoosts)
        {
            await boostService.NotifyBotsBoostChangedAsync(oldChannelId, oldSlot, removed: true);
        }

        foreach (var applied in appliedBoosts)
        {
            await boostService.NotifyBotsBoostChangedAsync(channelId, applied, removed: false);
        }

        await boostAnnouncementService.EnqueueAsync(channelId, input.UserId, slotsToApply.Count, channel.Broadcast);

        var updatedSlots = await boostService.GetUserActiveSlotsAsync(input.UserId, now);
        return await boostService.BuildMyBoostsResponseAsync(input, updatedSlots, now);
    }
}
