using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Schema.Wallet;

namespace MyTelegram.Messenger.Services.Wallets;

public sealed partial class WalletService
{
    private IMongoCollection<BsonDocument> Cards => database.GetCollection<BsonDocument>("wallet_cards");

    internal static TInputWalletCardSticker[] ValidateCard(RequestSetCardStickers request)
    {
        Require(request.Stickers.Count <= 10, "WALLET_CARD_STICKERS_TOO_MANY");
        var addresses = new HashSet<string>();
        foreach (var sticker in request.Stickers)
        {
            Require(sticker is TInputWalletCardSticker { NftAddress.Length: > 0 and <= 128,
                    Coordinates: TMediaAreaCoordinates c } s &&
                addresses.Add(s.NftAddress) && c.X is >= 0 and <= 100 && c.Y is >= 0 and <= 100 &&
                c.W is > 0 and <= 100 && c.H is > 0 and <= 100 && double.IsFinite(c.Rotation) &&
                c.Radius is null or (>= 0 and <= 100), "WALLET_CARD_STICKER_INVALID");
        }
        Require(request.BgNftAddress == null || addresses.Contains(request.BgNftAddress), "WALLET_CARD_BG_INVALID");
        return request.Stickers.Cast<TInputWalletCardSticker>().ToArray();
    }

    public async Task<ICard> SetCardAsync(long owner, RequestSetCardStickers request)
    {
        var stickers = ValidateCard(request);
        var wallet = Owned(await registry.Read(), owner);
        var card = await BuildCardAsync(wallet, stickers, request.BgNftAddress, true);
        Require((await registry.Read()).Active(owner)?.Generation == wallet.Generation);
        var id = $"{WalletNetwork.CachePrefix}:{owner}";
        await Cards.ReplaceOneAsync(Builders<BsonDocument>.Filter.Eq("_id", id), new BsonDocument
        {
            ["_id"] = id, ["Generation"] = wallet.Generation, ["Revision"] = ObjectId.GenerateNewId(),
            ["Layout"] = new BsonBinaryData(request.ToBytes()!)
        }, new ReplaceOptions { IsUpsert = true });
        return card;
    }

    public async Task<ICard?> GetCardAsync(long owner)
    {
        var feature = WalletNetwork.IsMainnet ? WalletNetwork.Feature : "wallet_available";
        if (!config.GetBoolValue(feature, false)) return null;
        var wallet = (await registry.Read()).Active(owner);
        if (wallet == null) return null;
        var f = Builders<BsonDocument>.Filter;
        var id = f.Eq("_id", $"{WalletNetwork.CachePrefix}:{owner}");
        var row = await Cards.Find(id).FirstOrDefaultAsync();
        if (row == null) return await BuildCardAsync(wallet, [], null, false);
        var revision = id & f.Eq("Revision", row["Revision"]);
        if (wallet.Generation != row["Generation"].AsString)
        {
            await Cards.DeleteOneAsync(revision);
            return null;
        }
        var request = row["Layout"].AsBsonBinaryData.Bytes.ToTObject<RequestSetCardStickers>()!;
        var stickers = ValidateCard(request);
        var card = await BuildCardAsync(wallet, stickers, request.BgNftAddress, false);
        if ((card.Stickers?.Count ?? 0) != stickers.Length || (card.BgNftItem == null && request.BgNftAddress != null))
        {
            var retained = card.Stickers?.Cast<TCardSticker>().Select(s => ((TNftItem)s.Nft).Address).ToHashSet() ?? [];
            request.Stickers = [.. stickers.Where(s => retained.Contains(s.NftAddress))];
            if (card.BgNftItem == null) request.BgNftAddress = null;
            await Cards.UpdateOneAsync(revision, Builders<BsonDocument>.Update
                .Set("Layout", new BsonBinaryData(request.ToBytes()!)).Set("Revision", ObjectId.GenerateNewId()));
        }
        return card;
    }

    private async Task<TCard> BuildCardAsync(WalletBinding wallet, TInputWalletCardSticker[] stickers,
        string? background, bool strict)
    {
        var card = new TCard { Address = wallet.Address, Balance = ((TWalletState)await State(wallet)).Balance };
        if (stickers.Length == 0) return card;
        var owned = new Dictionary<string, TNftItem>();
        var wanted = stickers.Select(s => s.NftAddress).ToHashSet();
        for (int offset = 0; owned.Count < wanted.Count; offset += 100)
        {
            var page = await LoadNftsAsync(wallet.Address, offset, 100);
            foreach (var nft in page.Cast<TNftItem>())
                if (wanted.Contains(nft.Address)) owned[nft.Address] = nft;
            if (page.Count < 100) break;
        }
        foreach (var sticker in stickers)
        {
            if (!owned.TryGetValue(sticker.NftAddress, out var nft))
            {
                Require(!strict, "WALLET_CARD_STICKER_INVALID");
                continue;
            }
            card.Stickers ??= [];
            card.Stickers.Add(new TCardSticker { Coordinates = sticker.Coordinates, Nft = nft });
            if (background != nft.Address) continue;
            if (nft.Gift is TStarGiftUnique gift && gift.Slug.LastIndexOf('-') is var end && end > 0 &&
                config.GetStringListValue("wallet_card_bg_gifts")?.Contains(gift.Slug[..end]) == true)
                card.BgNftItem = nft;
            else Require(!strict, "WALLET_CARD_BG_INVALID");
        }
        return card;
    }
}
