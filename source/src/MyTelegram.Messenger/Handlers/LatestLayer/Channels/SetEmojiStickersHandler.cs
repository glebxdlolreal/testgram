using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Extensions;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Boosts;
using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Channels;
using MyTelegram.Messenger.Services.Stickers;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Channels;

/// <summary>
/// Set a <a href="https://corefork.telegram.org/api/custom-emoji">custom emoji stickerset</a> for supergroups. Only usable after reaching at least the <a href="https://corefork.telegram.org/api/boost">boost level »</a> specified in the <a href="https://corefork.telegram.org/api/config#group-emoji-stickers-level-min"><code>group_emoji_stickers_level_min</code> »</a> config parameter.
/// Possible errors
/// Code Type Description
/// 400 CHANNEL_INVALID The provided channel is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/channels.setEmojiStickers"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class SetEmojiStickersHandler(
    IAccessHashHelper2 accessHashHelper2,
    IChannelAppService channelAppService,
    IChannelAdminRightsChecker channelAdminRightsChecker,
    IBoostLevelCalculator boostLevelCalculator,
    IAppConfigHelper appConfigHelper,
    IStickerSetStore stickerSetStore,
    IMongoDatabase mongoDatabase,
    ICommandBus commandBus,
    IEventBus eventBus,
    IChannelInputResolver? channelInputResolver = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Channels.RequestSetEmojiStickers, IBool>
{
    private const int DefaultMinLevel = 4;

    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Channels.RequestSetEmojiStickers obj)
    {
        long channelId;
        if (channelInputResolver != null)
        {
            channelId = await channelInputResolver.ResolveChannelIdAsync(input, obj.Channel);
        }
        else if (obj.Channel is TInputChannel inputChannel)
        {
            await accessHashHelper2.CheckAccessHashAsync(input, obj.Channel);
            channelId = inputChannel.ChannelId;
        }
        else
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return null!;
        }

        var channelReadModel = await channelAppService.GetAsync((long?)channelId);
        if (channelReadModel == null || channelReadModel.Broadcast || channelReadModel.IsMonoforum)
        {
            RpcErrors.RpcErrors400.ChannelInvalid.ThrowRpcError();
            return null!;
        }

        await channelAdminRightsChecker.CheckAdminRightAsync(channelId, input.UserId, p => p.ChangeInfo);

        long? newStickersetId = null;
        long newAccessHash = 0;

        if (obj.Stickerset is TInputStickerSetEmpty)
        {
            // Clearing the group emoji pack is always allowed without boost level gating.
        }
        else if (obj.Stickerset is TInputStickerSetID or TInputStickerSetShortName)
        {
            var lookup = await stickerSetStore.FindAsync(obj.Stickerset);
            if (lookup.Set == null || stickerSetStore.GetStickerSetType(lookup.Set) != StickerSetType.CustomEmoji)
            {
                RpcErrors.RpcErrors400.StickersetInvalid.ThrowRpcError();
                return null!;
            }

            var minLevel = appConfigHelper.GetInt32Value("group_emoji_stickers_level_min", DefaultMinLevel);
            var currentLevel = await boostLevelCalculator.GetLevelAsync(channelId);
            if (currentLevel < minLevel)
            {
                RpcErrors.RpcErrors400.BoostsRequired.ThrowRpcError();
                return null!;
            }

            newStickersetId = lookup.Set.GetInt64("StickerSetId");
            newAccessHash = lookup.Set.GetInt64("AccessHash");
        }
        else
        {
            RpcErrors.RpcErrors400.StickersetInvalid.ThrowRpcError();
            return null!;
        }

        // Resolve previous pack (checking legacy EmojiSet field if read model hasn't replayed yet)
        var prevStickersetId = channelReadModel.EmojiStickerSetId;
        if (!prevStickersetId.HasValue)
        {
            var channelDoc = await mongoDatabase.GetCollection<BsonDocument>("eventflow-channelreadmodel")
                .Find(Builders<BsonDocument>.Filter.Eq("ChannelId", channelId))
                .FirstOrDefaultAsync();
            if (channelDoc != null && channelDoc.Contains("EmojiSet") && !channelDoc["EmojiSet"].IsBsonNull)
            {
                var legacyId = BoostDocumentReader.GetInt64(channelDoc, "EmojiSet");
                if (legacyId > 0)
                {
                    prevStickersetId = legacyId;
                }
            }
        }

        long prevAccessHash = 0;
        if (prevStickersetId.HasValue)
        {
            var prevDoc = await stickerSetStore.FindByIdAsync(prevStickersetId.Value);
            if (prevDoc != null)
            {
                prevAccessHash = prevDoc.GetInt64("AccessHash");
            }
        }

        var command = new SetEmojiStickersCommand(
            ChannelId.Create(channelId),
            input.ToRequestInfo(),
            newStickersetId);
        await commandBus.PublishAsync(command);
        channelAppService.InvalidateCache(channelId);
        await eventBus.PublishAsync(new ChannelCacheInvalidatedEvent(channelId));

        await AdminLogHelper.LogChangeEmojiStickerSet(
            mongoDatabase,
            channelId,
            input.UserId,
            ToInputStickerSet(prevStickersetId, prevAccessHash),
            ToInputStickerSet(newStickersetId, newAccessHash));

        return null!;
    }

    private static IInputStickerSet ToInputStickerSet(long? stickersetId, long accessHash)
    {
        return stickersetId.HasValue
            ? new TInputStickerSetID { Id = stickersetId.Value, AccessHash = accessHash }
            : new TInputStickerSetEmpty();
    }
}
