using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Schema.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>Looks up a collectible by slug. See https://corefork.telegram.org/method/payments.getUniqueStarGift</summary>
internal sealed class GetUniqueStarGiftHandler(
    IMongoDatabase mongoDatabase,
    IUserConverterService userConverterService,
    IChatConverterService chatConverterService)
    : RpcResultObjectHandler<RequestGetUniqueStarGift, IUniqueStarGift>
{
    protected override async Task<IUniqueStarGift> HandleCoreAsync(IRequestInput input, RequestGetUniqueStarGift obj)
    {
        var doc = await mongoDatabase.GetCollection<UniqueStarGiftDocument>("unique-star-gifts")
            .Find(d => d.Slug == obj.Slug).FirstOrDefaultAsync();

        if (doc == null) RpcErrors.RpcErrors400.StargiftSlugInvalid.ThrowRpcError();
        if (doc!.Burned) StarGiftErrors.Throw("STARGIFT_ALREADY_BURNED");

        var users = new TVector<IUser>();
        var chats = new TVector<IChat>();

        // Collect user ids referenced by the gift so the client can resolve them
        // (owner, original sender, original recipient). Without this the client
        // renders these peers as "Deleted Account".
        var userIds = new HashSet<long>();
        var channelIds = new HashSet<long>();
        if (doc.OwnerUserId > 0) userIds.Add(doc.OwnerUserId);
        if (doc.OwnerChannelId > 0) channelIds.Add(doc.OwnerChannelId);
        if (!doc.OriginalDetailsDropped)
        {
            if (!doc.NameHidden && doc.FromUserId > 0) userIds.Add(doc.FromUserId);
            if (doc.OriginalRecipientUserId > 0) userIds.Add(doc.OriginalRecipientUserId);
        }

        if (doc.ThemePeerId is > 0)
        {
            if (doc.ThemePeerType == (int)PeerType.Channel)
            {
                channelIds.Add(doc.ThemePeerId.Value);
            }
            else
            {
                userIds.Add(doc.ThemePeerId.Value);
            }
        }

        var themeAvailable = doc.ThemeAvailable;
        if (!themeAvailable && doc.GiftId > 0)
        {
            var giftType = await mongoDatabase.GetCollection<StarGiftDocument>("star-gifts")
                .Find(g => g.GiftId == doc.GiftId)
                .FirstOrDefaultAsync();
            if (giftType?.ThemeAvailable == true)
            {
                themeAvailable = true;
            }
        }

        if (userIds.Count > 0)
        {
            var userList = await userConverterService.GetUserListAsync(input, userIds.ToList());
            foreach (var user in userList)
            {
                users.Add(user);
            }
        }

        if (channelIds.Count > 0)
        {
            var channelList = await chatConverterService.GetChannelListAsync(input, channelIds.ToList());
            foreach (var channel in channelList)
            {
                chats.Add(channel);
            }
        }

        await UpgradeAttributeHelper.ApplyCraftAvailabilityAsync(mongoDatabase, [doc]);
        return new TUniqueStarGift
        {
            Gift = UniqueStarGiftHelper.ToTl(doc, themeAvailableOverride: themeAvailable),
            Chats = chats,
            Users = users
        };
    }
}
