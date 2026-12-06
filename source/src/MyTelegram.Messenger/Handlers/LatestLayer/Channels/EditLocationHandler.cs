namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;
/// <summary>
/// Edit location of geogroup, see <a href="https://corefork.telegram.org/api/nearby">here »</a> for more info on geogroups.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHAT_ADMIN_REQUIRED You must be an admin in this chat to do this.
/// 400 CHAT_NOT_MODIFIED No changes were made to chat information because the new information you passed is identical to the current information.
/// 400 MEGAGROUP_GEO_REQUIRED This method can only be invoked on a geogroup.
/// 400 MEGAGROUP_REQUIRED You can only use this method on a supergroup.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.editLocation"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class EditLocationHandler(
    IAccessHashHelper2 accessHashHelper2,
    IChannelAppService channelAppService,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    ICommandBus commandBus)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestEditLocation, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Channels.RequestEditLocation obj)
    {
        if (obj.Channel is not TInputChannel inputChannel)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return null!;
        }

        await accessHashHelper2.CheckAccessHashAsync(input, obj.Channel);
        var channel = await channelAppService.GetAsync(inputChannel.ChannelId);
        if (channel == null || channel.IsDeleted)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
        }

        if (channel!.Broadcast)
        {
            RpcErrors.RpcErrors400.MegagroupRequired.ThrowRpcError();
        }

        await channelAdminRightsChecker.CheckAdminRightAsync(
            inputChannel.ChannelId,
            input.UserId,
            rights => rights.ChangeInfo,
            RpcErrors.RpcErrors400.ChatAdminRequired);

        GeoPoint? newGeoPoint = obj.GeoPoint switch
        {
            TInputGeoPoint gp => ValidateGeoPoint(gp),
            TInputGeoPointEmpty => null,
            _ => null
        };

        var newAddress = newGeoPoint == null ? null : obj.Address ?? string.Empty;

        // If channel has never been a geogroup and caller passes empty geo_point, reject.
        if (channel.GeoPoint == null && newGeoPoint == null)
        {
            RpcErrors.RpcErrors400.MegagroupGeoRequired.ThrowRpcError();
        }

        if (Equals(channel.GeoPoint, newGeoPoint) &&
            string.Equals(channel.Address ?? string.Empty, newAddress ?? string.Empty, StringComparison.Ordinal))
        {
            RpcErrors.RpcErrors400.ChatNotModified.ThrowRpcError();
        }

        var command = new EditLocationCommand(
            ChannelId.Create(inputChannel.ChannelId),
            input.ToRequestInfo(),
            newGeoPoint,
            newAddress);
        await commandBus.PublishAsync(command);
        return null!;
    }

    private static GeoPoint ValidateGeoPoint(TInputGeoPoint gp)
    {
        if (double.IsNaN(gp.Lat) || double.IsNaN(gp.Long) || gp.Lat is < -90 or > 90 || gp.Long is < -180 or > 180)
        {
            RpcErrors.RpcErrors400.GeoPointInvalid.ThrowRpcError();
        }

        return new GeoPoint(gp.Lat, gp.Long, gp.AccuracyRadius);
    }
}
