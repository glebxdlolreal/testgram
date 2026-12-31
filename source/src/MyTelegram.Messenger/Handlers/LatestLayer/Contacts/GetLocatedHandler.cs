using MyTelegram.Messenger.Services.ActionBar;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;
/// <summary>
/// Get users and geochats near you, see <a href="https://corefork.telegram.org/api/nearby">here »</a> for more info.
/// Possible errors
/// Code Type Description
/// 406 BUSINESS_ADDRESS_ACTIVE The user is currently advertising a <a href="https://corefork.telegram.org/api/business#location">Business Location</a>, the location may only be changed (or removed) using <a href="https://corefork.telegram.org/method/account.updateBusinessLocation">account.updateBusinessLocation »</a>.  .
/// 400 GEO_POINT_INVALID Invalid geoposition provided.
/// 406 USERPIC_PRIVACY_REQUIRED You need to disable privacy settings for your profile picture in order to make your geolocation public.
/// 406 USERPIC_UPLOAD_REQUIRED You must have a profile picture to publish your geolocation.
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.getLocated"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class GetLocatedHandler(
    IGeoLocationService geoLocationService,
    IUserAppService userAppService,
    IUserConverterService userConverterService,
    IChatConverterService chatConverterService,
    IChannelAppService channelAppService,
    IPhotoAppService photoAppService,
    IQueryProcessor queryProcessor)
    : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestGetLocated, MyTelegram.Schema.IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Contacts.RequestGetLocated obj)
    {
        if (obj.GeoPoint is TInputGeoPointEmpty)
        {
            if (obj.SelfExpires is 0)
            {
                await geoLocationService.SaveUserLocationAsync(input.UserId, 0, 0, 0, CurrentDate);
            }

            return EmptyUpdates();
        }

        if (obj.GeoPoint is not TInputGeoPoint geoPoint)
        {
            RpcErrors.RpcErrors400.GeoPointInvalid.ThrowRpcError();
            return null!;
        }

        if (double.IsNaN(geoPoint.Lat) || double.IsNaN(geoPoint.Long) ||
            geoPoint.Lat is < -90 or > 90 || geoPoint.Long is < -180 or > 180)
        {
            RpcErrors.RpcErrors400.GeoPointInvalid.ThrowRpcError();
        }

        var now = CurrentDate;
        await geoLocationService.SaveUserLocationAsync(input.UserId, geoPoint.Lat, geoPoint.Long, obj.SelfExpires, now);

        if (obj.Background)
        {
            return EmptyUpdates();
        }

        var nearbyUsers = await geoLocationService.FindNearbyUsersAsync(input.UserId, geoPoint.Lat, geoPoint.Long, now);
        var nearbyChannels = await geoLocationService.FindNearbyGeoChannelsAsync(geoPoint.Lat, geoPoint.Long);

        var locatedPeers = new TVector<IPeerLocated>();
        var userIds = new List<long>();
        foreach (var item in nearbyUsers)
        {
            var user = await userAppService.GetAsync(item.UserId);
            if (user == null || user.IsDeleted == true || user.Bot)
            {
                continue;
            }

            userIds.Add(item.UserId);
            locatedPeers.Add(new TPeerLocated
            {
                Peer = new TPeerUser { UserId = item.UserId },
                Expires = item.ExpiresAt,
                Distance = item.DistanceMeters
            });
        }

        var chats = new List<IChat>();
        if (nearbyChannels.Count > 0)
        {
            var channelIds = nearbyChannels.Select(p => p.ChannelId).ToList();
            var channelModels = await channelAppService.GetListAsync(channelIds);
            var channelDict = channelModels.ToDictionary(p => p.ChannelId);
            var photoIds = channelModels.Where(p => p.PhotoId.HasValue).Select(p => p.PhotoId!.Value).Distinct().ToList();
            var photos = photoIds.Count > 0
                ? (await photoAppService.GetListAsync(photoIds)).ToDictionary(p => p.PhotoId)
                : [];
            var members = await queryProcessor.ProcessAsync(new GetChannelMemberListByChannelIdListQuery(input.UserId, channelIds));
            var memberDict = members.ToDictionary(p => p.ChannelId);

            foreach (var item in nearbyChannels)
            {
                if (!channelDict.TryGetValue(item.ChannelId, out var ch))
                {
                    continue;
                }

                IPhotoReadModel? photo = null;
                if (ch.PhotoId.HasValue)
                {
                    photos.TryGetValue(ch.PhotoId.Value, out photo);
                }

                memberDict.TryGetValue(ch.ChannelId, out var member);
                chats.Add(chatConverterService.ToChannel(input, ch, photo, member, member == null || member.Left));

                locatedPeers.Add(new TPeerLocated
                {
                    Peer = new TPeerChannel { ChannelId = ch.ChannelId },
                    Expires = now + 3600,
                    Distance = item.DistanceMeters
                });
            }
        }

        await chatConverterService.ApplyChannelDecorationsAsync(input, chats);

        var tlUsers = userIds.Count > 0
            ? await userConverterService.GetUserListAsync(input, userIds, skipSetContactProperties: false, skipCheckPrivacy: false)
            : [];

        return new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdatePeerLocated { Peers = locatedPeers }),
            Users = new TVector<IUser>(tlUsers),
            Chats = new TVector<IChat>(chats),
            Date = now,
            Seq = 0
        };
    }

    private TUpdates EmptyUpdates() => new()
    {
        Chats = new TVector<IChat>(),
        Users = new TVector<IUser>(),
        Date = CurrentDate,
        Updates = new TVector<IUpdate>(),
        Seq = 0
    };
}
