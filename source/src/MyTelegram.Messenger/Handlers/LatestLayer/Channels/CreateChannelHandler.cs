using MyTelegram.Messenger.Services.HistoryTTL;
using MyTelegram.Messenger.Services.Premium;
using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;
/// <summary>
/// Create a <a href="https://corefork.telegram.org/api/channel">supergroup/channel</a>.
/// Possible errors
/// Code Type Description
/// 400 ADDRESS_INVALID The specified geopoint address is invalid.
/// 400 CHANNELS_ADMIN_LOCATED_TOO_MUCH The user has reached the limit of public geogroups.
/// 400 CHANNELS_TOO_MUCH You have joined too many channels/supergroups.
/// 400 CHAT_ABOUT_TOO_LONG Chat about too long.
/// 500 CHAT_INVALID Invalid chat.
/// 400 CHAT_TITLE_EMPTY No chat title provided.
/// 400 TTL_PERIOD_INVALID The specified TTL period is invalid.
/// 406 USER_RESTRICTED You're spamreported, you can't create channels or chats.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.createChannel"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class CreateChannelHandler(
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IRandomHelper randomHelper,
    IMongoDatabase mongoDatabase,
    IPremiumLimitGuard premiumLimitGuard,
    IUserDefaultHistoryTtlStore? defaultHistoryTtlStore = null) : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestCreateChannel, MyTelegram.Schema.IUpdates>
{
    private const int MaxTitleLength = 128;

    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestCreateChannel obj)
    {
        if (string.IsNullOrWhiteSpace(obj.Title))
        {
            RpcErrors.RpcErrors400.ChatTitleEmpty.ThrowRpcError();
        }

        if (obj.Title.Length > MaxTitleLength)
        {
            RpcErrors.RpcErrors400.TitleInvalid.ThrowRpcError();
        }

        if (obj.About?.Length > MyTelegramConsts.ChatAboutMaxLength)
        {
            RpcErrors.RpcErrors400.ChatAboutTooLong.ThrowRpcError();
        }

        // The creator becomes a member, so channels_limit applies.
        await premiumLimitGuard.EnsureCanJoinChannelAsync(input.UserId);

        if (obj.TtlPeriod.HasValue && (obj.TtlPeriod.Value < 0 || obj.TtlPeriod.Value > 31536000))
        {
            RpcErrors.RpcErrors400.TtlPeriodInvalid.ThrowRpcError();
        }

        var ttl = obj.TtlPeriod is > 0 ? obj.TtlPeriod : null;
        var ttlFromDefaultSetting = false;
        if (!obj.TtlPeriod.HasValue && defaultHistoryTtlStore != null)
        {
            var defaultTtl = await defaultHistoryTtlStore.GetAsync(input.UserId);
            if (defaultTtl > 0)
            {
                ttl = defaultTtl;
                ttlFromDefaultSetting = true;
            }
        }

        var channelId = await idGenerator.NextLongIdAsync(IdType.ChannelId);
        var accessHash = randomHelper.NextInt64();
        var date = DateTime.UtcNow.ToTimestamp();
        var megagroup = obj.Megagroup;
        if (!obj.Broadcast)
        {
            megagroup = true;
        }

        GeoPoint? geoPoint = null;
        switch (obj.GeoPoint)
        {
            case TInputGeoPoint inputGeoPoint:
                geoPoint = new GeoPoint(inputGeoPoint.Lat, inputGeoPoint.Long, inputGeoPoint.AccuracyRadius);
                break;
        }

        var command = new CreateChannelCommand(ChannelId.Create(channelId), input.ToRequestInfo(), channelId, input.UserId, obj.Broadcast, megagroup, obj.Title, obj.About ?? string.Empty, geoPoint, obj.Address, accessHash, date, randomHelper.NextInt64(), new TMessageActionChannelCreate { Title = obj.Title }, ttl, false, null, null, null, ttlFromDefaultSetting: ttlFromDefaultSetting, forum: obj.Forum);
        await commandBus.PublishAsync(command);
        if (obj.Forum)
        {
            await ForumTopicHelper.EnsureGeneralTopicAsync(mongoDatabase, channelId, input.UserId);
        }

        return null !;
    }
}
