using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Extensions;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Stickers;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Associate a stickerset to the supergroup.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// 400 CHAT_ID_INVALID The provided chat id is invalid.
/// 400 PARTICIPANTS_TOO_FEW Not enough participants.
/// 406 STICKERSET_OWNER_ANONYMOUS Provided stickerset can't be installed as group stickerset to prevent admin deanonymization.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.setStickers"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SetStickersHandler(
    IChannelInputResolver channelInputResolver,
    IChannelAppService channelAppService,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IStickerSetStore stickerSetStore,
    IMongoDatabase mongoDatabase,
    ICommandBus commandBus,
    IEventBus eventBus,
    IChannelUpdateNotifier channelUpdateNotifier)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestSetStickers, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Channels.RequestSetStickers obj)
    {
        var channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        var channelReadModel = await channelAppService.GetAsync((long?)channelId);
        if (channelReadModel == null || channelReadModel.IsDeleted || channelReadModel.Broadcast || channelReadModel.IsMonoforum)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return null!;
        }

        await channelAdminRightsChecker.CheckAdminRightAsync(channelId, input.UserId, p => p.ChangeInfo);

        long? newStickersetId = null;
        long? newAccessHash = null;
        string? newTitle = null;
        string? newShortName = null;
        int newCount = 0;
        int newHash = 0;

        if (obj.Stickerset is TInputStickerSetEmpty)
        {
            // Empty input clears the group's stickerset.
        }
        else if (obj.Stickerset is TInputStickerSetID or TInputStickerSetShortName)
        {
            var lookup = await stickerSetStore.FindAsync(obj.Stickerset);
            if (lookup.Set == null || stickerSetStore.GetStickerSetType(lookup.Set) != StickerSetType.Regular)
            {
                RpcErrors.RpcErrors400.StickersetInvalid.ThrowRpcError();
                return null!;
            }

            // Prevent deanonymization if the stickerset's creator is an anonymous admin of this group.
            var ownerUserId = TryGetOwnerUserId(lookup.Set);
            if (ownerUserId.HasValue)
            {
                var ownerAdmin = channelReadModel.AdminList.FirstOrDefault(a => a.UserId == ownerUserId.Value);
                if (ownerAdmin?.AdminRights.Anonymous == true)
                {
                    RpcErrors.RpcErrors406.StickersetOwnerAnonymous.ThrowRpcError();
                }
            }

            newStickersetId = lookup.Set.GetInt64("StickerSetId");
            newAccessHash = lookup.Set.GetInt64("AccessHash");
            newTitle = lookup.Set.GetValue("Title", BsonNull.Value).IsString
                ? lookup.Set["Title"].AsString
                : string.Empty;
            newShortName = lookup.Set.GetValue("ShortName", BsonNull.Value).IsString
                ? lookup.Set["ShortName"].AsString
                : lookup.Set.GetValue("Slug", BsonNull.Value).IsString
                    ? lookup.Set["Slug"].AsString
                    : string.Empty;
            newCount = lookup.Set.GetInt32("Count");
            newHash = lookup.Set.GetInt32("Hash");
        }
        else
        {
            RpcErrors.RpcErrors400.StickersetInvalid.ThrowRpcError();
            return null!;
        }

        var prevStickersetId = channelReadModel.StickerSetId;
        long prevAccessHash = 0;
        if (prevStickersetId.HasValue)
        {
            var prevDoc = await stickerSetStore.FindByIdAsync(prevStickersetId.Value);
            if (prevDoc != null)
            {
                prevAccessHash = prevDoc.GetInt64("AccessHash");
            }
        }

        var command = new SetChannelStickerSetCommand(
            ChannelId.Create(channelId),
            input.ToRequestInfo(),
            newStickersetId,
            newAccessHash,
            newTitle,
            newShortName,
            newCount,
            newHash);
        await commandBus.PublishAsync(command);

        channelAppService.InvalidateCache(channelId);
        await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(channelId));

        await AdminLogHelper.LogChangeStickerSet(
            mongoDatabase,
            channelId,
            input.UserId,
            ToInputStickerSet(prevStickersetId, prevAccessHash),
            ToInputStickerSet(newStickersetId, newAccessHash ?? 0));

        await channelUpdateNotifier.NotifyChannelChangedAsync(input, channelId);
        return new TBoolTrue();
    }

    private static long? TryGetOwnerUserId(BsonDocument stickerSetDoc)
    {
        foreach (var field in new[] { "CreatorUserId", "OwnerUserId", "UserId" })
        {
            if (stickerSetDoc.TryGetValue(field, out var val) && !val.IsBsonNull)
            {
                var id = val.BsonType switch
                {
                    BsonType.Int64 => val.AsInt64,
                    BsonType.Int32 => val.AsInt32,
                    BsonType.Double => (long)val.AsDouble,
                    _ => 0L
                };
                if (id > 0)
                {
                    return id;
                }
            }
        }

        return null;
    }

    private static IInputStickerSet ToInputStickerSet(long? stickersetId, long accessHash)
    {
        return stickersetId.HasValue
            ? new TInputStickerSetID { Id = stickersetId.Value, AccessHash = accessHash }
            : new TInputStickerSetEmpty();
    }
}
