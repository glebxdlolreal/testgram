using System.Buffers.Binary;
using System.Security.Cryptography;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;
using MyTelegram.Messenger.Helpers;

namespace MyTelegram.Messenger.Services.Themes;

internal static class ShareThemeStore
{
    private static readonly RpcError Invalid = new(400, "SHARE_THEME_INVALID");

    internal static async Task RequirePublicChannelAsync(IChannelAppService channels, long id)
    {
        var channel = await channels.GetAsync((long?)id);
        if (channel == null || channel.IsDeleted || (string.IsNullOrEmpty(channel.UserName) &&
            channel.Usernames?.Any(n => n.Active && !n.Expired && n.Username.Length > 0) != true))
            RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
    }

    internal static void Validate(TShareThemeEmojiBackdrop theme)
    {
        if (theme.BackdropId == null && theme.Emojis is not { Count: > 0 })
            Invalid.ThrowRpcError();
        if (theme.Emojis?.Count > 6)
            RpcErrors.RpcErrors400.ReactionsTooMany.ThrowRpcError();
        foreach (var reaction in theme.Emojis ?? [])
        {
            if (reaction is TReactionCustomEmoji { DocumentId: > 0 }) continue;
            if (reaction is TReactionEmoji { Emoticon: { Length: > 0 and <= 64 } text } &&
                System.Globalization.StringInfo.ParseCombiningCharacters(text).Length == 1 &&
                (char.ConvertToUtf32(text, 0) is >= 0x1f000 and <= 0x1faff or >= 0x203c and <= 0x3299
                    or 0xa9 or 0xae || text.EndsWith('\u20e3'))) continue;
            RpcErrors.RpcErrors400.ReactionInvalid.ThrowRpcError();
        }
    }

    public static async Task<IShareThemeBackdrops> BackdropsAsync(IMongoDatabase db, int hash)
    {
        var rows = await db.GetCollection<UpgradeConfigEntry>("star-gift-upgrade-config")
            .Find(b => b.Type == "backdrop" && b.BackdropId != null && b.CenterColor != null &&
                       b.EdgeColor != null && b.PatternColor != null && b.TextColor != null)
            .SortBy(b => b.BackdropId).ThenBy(b => b.GiftId).ThenBy(b => b.Name).ToListAsync();
        TVector<IShareThemeBackdropOption> backdrops = [.. rows.DistinctBy(b => b.BackdropId).Select(b => new TShareThemeBackdropOption
        {
            BackdropId = b.BackdropId!.Value, Name = b.Name, CenterColor = b.CenterColor!.Value,
            EdgeColor = b.EdgeColor!.Value, PatternColor = b.PatternColor!.Value, TextColor = b.TextColor!.Value
        })];
        var current = BinaryPrimitives.ReadInt32LittleEndian(SHA256.HashData(backdrops.ToBytes()!));
        if (current == 0) current = 1;
        return current == hash ? new TShareThemeBackdropsNotModified()
            : new TShareThemeBackdrops { Hash = current, Backdrops = backdrops };
    }

    public static async Task<IShareTheme?> ReadAsync(IMongoDatabase db, long peerId, bool channel)
    {
        var row = await db.GetCollection<BsonDocument>("share_themes")
            .Find(Builders<BsonDocument>.Filter.Eq("_id", peerId)).FirstOrDefaultAsync();
        if (row == null) return null;
        if (row.TryGetValue("GiftSlug", out var slug))
        {
            var gift = await db.GetCollection<UniqueStarGiftDocument>("unique-star-gifts")
                .Find(g => g.Slug == slug.AsString && !g.Burned && g.OwnerChannelId == (channel ? peerId : 0) &&
                           (channel || g.OwnerUserId == peerId)).FirstOrDefaultAsync();
            return gift == null ? null : new TShareThemeGift { Stargift = UniqueStarGiftHelper.ToTl(gift) };
        }

        return row["Theme"].AsBsonBinaryData.Bytes.ToTObject<IShareTheme>();
    }

    public static async Task SaveAsync(IMongoDatabase db, IStarGiftAccessService gifts, IRequestInput input,
        Peer peer, IShareTheme theme)
    {
        var collection = db.GetCollection<BsonDocument>("share_themes");
        var filter = Builders<BsonDocument>.Filter.Eq("_id", peer.PeerId);
        var row = new BsonDocument("_id", peer.PeerId);
        switch (theme)
        {
            case TShareThemeDefault:
                await collection.DeleteOneAsync(filter);
                return;
            case TShareThemeEmojiBackdrop emojis:
                Validate(emojis);
                if (emojis.BackdropId is { } id &&
                    !await db.GetCollection<UpgradeConfigEntry>("star-gift-upgrade-config")
                        .Find(b => b.Type == "backdrop" && b.BackdropId == id && b.CenterColor != null &&
                            b.EdgeColor != null && b.PatternColor != null && b.TextColor != null).AnyAsync())
                    Invalid.ThrowRpcError();
                var ids = emojis.Emojis?.OfType<TReactionCustomEmoji>().Select(r => r.DocumentId).Distinct().ToArray() ?? [];
                if (ids.Length > 0 && (await CustomEmojiAttributeHelper.LoadAsync(db, ids)).Count != ids.Length)
                    RpcErrors.RpcErrors400.ReactionInvalid.ThrowRpcError();
                row["Theme"] = new BsonBinaryData(emojis.ToBytes()!);
                break;
            case TInputShareThemeGift selected:
                var (gift, owner) = await gifts.ResolveSavedAsync(input, selected.Stargift);
                if (!gift.IsUnique || gift.UniqueSlug == null || !owner.CanManage ||
                    (peer.PeerType == PeerType.Channel ? owner.ChannelId != peer.PeerId : owner.UserId != input.UserId || owner.ChannelId != 0))
                    StarGiftErrors.OwnerInvalid();
                row["GiftSlug"] = gift.UniqueSlug!;
                break;
            default:
                Invalid.ThrowRpcError();
                return;
        }
        await collection.ReplaceOneAsync(filter, row, new ReplaceOptions { IsUpsert = true });
    }
}
