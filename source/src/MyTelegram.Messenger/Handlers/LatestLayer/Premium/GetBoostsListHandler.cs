using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Schema;
using MyTelegram.Schema.Premium;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Premium;

/// <summary>
/// Obtains info about the boosts that were applied to a certain channel or supergroup (admins only).
/// Possible errors
/// Code Type Description
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 PEER_ID_INVALID The provided peer id is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/premium.getBoostsList"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetBoostsListHandler(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IAccessHashHelper2 accessHashHelper2,
    IChannelAppService channelAppService,
    IUserAppService userAppService,
    IUserConverterService userConverterService,
    IChannelAdminRightsChecker channelAdminRightsChecker)
    : RpcResultObjectHandler<RequestGetBoostsList, IBoostsList>
{
    private const int DefaultLimit = 20;
    private const int MaxLimit = 100;

    protected override async Task<IBoostsList> HandleCoreAsync(IRequestInput input, RequestGetBoostsList obj)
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

        await channelAdminRightsChecker.CheckAdminRightAsync(channelId, input.UserId, _ => true);

        var limit = obj.Limit > 0 ? Math.Min(obj.Limit, MaxLimit) : DefaultLimit;
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var collection = mongoDatabase.GetCollection<BsonDocument>(BoostSlotHelper.CollectionName);
        var rawDocs = await collection
            .Find(Builders<BsonDocument>.Filter.Eq("ChannelId", channelId))
            .ToListAsync();

        var active = rawDocs
            .Select(BoostDocumentReader.Parse)
            .Where(b => b.IsActive(now))
            .Where(b => !obj.Gifts || b.IsChannelGiftOrGiveaway)
            .OrderByDescending(b => b.Date)
            .ThenByDescending(b => b.Id, StringComparer.Ordinal)
            .ToList();

        // Count is the total multiplied boost count across all matching active boosts (not page size),
        // matching Android (ChannelBoostLayout), iOS (ChannelBoostersContext) and tdesktop (BoostsListSlice).
        var totalMultipliedCount = active.Sum(b => b.Multiplier);

        var remaining = ApplyOffset(active, obj.Offset);
        var page = remaining.Take(limit).ToList();
        var hasMore = remaining.Count > page.Count;
        string? nextOffset = hasMore && page.Count > 0
            ? FormatOffset(page[^1])
            : null;

        var boosts = new List<IBoost>(page.Count);
        var userIds = new HashSet<long>();

        foreach (var entry in page)
        {
            var tlBoost = entry.ToTBoost(input.UserId);
            boosts.Add(tlBoost);
            if (tlBoost.UserId is > 0)
            {
                userIds.Add(tlBoost.UserId.Value);
            }
        }

        var users = new List<IUser>();
        if (userIds.Count > 0)
        {
            var userReadModels = await userAppService.GetListAsync(userIds.ToList());
            users.AddRange(userReadModels.Select(u => (IUser)userConverterService.ToUser(input, u, layer: input.Layer)));
        }

        return new TBoostsList
        {
            Count = totalMultipliedCount,
            Boosts = new TVector<IBoost>(boosts),
            NextOffset = nextOffset,
            Users = new TVector<IUser>(users)
        };
    }

    private static string FormatOffset(ParsedBoostDocument lastItem) => $"{lastItem.Date}:{lastItem.Id}";

    private static List<ParsedBoostDocument> ApplyOffset(List<ParsedBoostDocument> sorted, string? offset)
    {
        if (string.IsNullOrEmpty(offset))
        {
            return sorted;
        }

        var colonIndex = offset.IndexOf(':');
        if (colonIndex > 0 && int.TryParse(offset[..colonIndex], out var cursorDate))
        {
            var cursorId = offset[(colonIndex + 1)..];
            return sorted
                .Where(item =>
                    item.Date < cursorDate ||
                    (item.Date == cursorDate && string.CompareOrdinal(item.Id, cursorId) < 0))
                .ToList();
        }

        if (int.TryParse(offset, out var numericOffset) && numericOffset > 0)
        {
            return sorted.Skip(numericOffset).ToList();
        }

        return sorted;
    }
}
