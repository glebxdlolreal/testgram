using MyTelegram.Messenger.Services.WebFiles;
using System.Text.Json;
using JsonSerializer = System.Text.Json.JsonSerializer;
using MyTelegram.Schema.Toncenter;
using MyTelegram.Schema.Wallet;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.StarGifts;

namespace MyTelegram.Messenger.Services.Wallets;

public sealed partial class WalletService
{
    public async Task<IApiResponse> PerformApiRequest(IRequestInput input, RequestPerformApiRequest obj)
    {
        Owned(await registry.Read(), input.UserId);
        var result = await engine.Call("proxy", new { obj.Endpoint, obj.Query, obj.Post, obj.Payload });
        return new TApiResponse { Response = new TDataJSON { Data = result.GetRawText() } };
    }

    public async Task<IStreamingUrl> GetStreamingUrl(IRequestInput input, RequestGetStreamingUrl _)
    {
        Owned(await registry.Read(), input.UserId);
        var result = await engine.Call("stream", new { });
        return new TStreamingUrl { Url = result.Text("url"), Expires = (int)result.Number("expires") };
    }

    public Task<IUpdates> GetGaslessInfo(IRequestInput input, RequestGetGaslessInfo _)
    {
        new RpcError(400, "WALLET_GASLESS_UNAVAILABLE").ThrowRpcError();
        throw new System.Diagnostics.UnreachableException();
    }

    public Task<IExistingBalance> GetExistingWaltBalance(IRequestInput input, RequestGetExistingWaltBalance _)
    {
        Require(!WalletNetwork.IsMainnet, "WALT_UNAVAILABLE");
        return walt.Get(input.UserId);
    }

    private static int Offset(string text, int limit)
    {
        if (text.Length == 0) text = "0";
        Require(int.TryParse(text, out var offset) && offset is >= 0 and <= 10000000 && limit is >= 1 and <= 100,
            "OFFSET_INVALID");
        return offset;
    }

    public async Task<INftItems> GetNfts(IRequestInput input, RequestGetNfts obj)
    {
        var wallet = Owned(await registry.Read(), input.UserId);
        var offset = Offset(obj.Offset, obj.Limit);
        var items = await LoadNftsAsync(wallet, offset, obj.Limit);
        return new TNftItems { Items = items, NextOffset = items.Count == obj.Limit ? (offset + obj.Limit).ToString() : null };
    }

    private async Task<TVector<INftItem>> LoadNftsAsync(WalletBinding wallet, int offset, int limit)
    {
        var result = await engine.Call("nfts", new { address = wallet.Address, offset, limit });
        var items = new TVector<INftItem>();
        foreach (var nft in result.EnumerateArray())
        {
            if (WalletNftMapper.ToItem(nft) is { } item) items.Add(item);
        }
        await AttachGiftDataAsync(database, items.Cast<TNftItem>(), new GiftMedia(giftIssuer.Origin, wallet.Owner, webFiles, webRegistrar, webSigner));
        return items;
    }

    internal sealed record GiftMedia(string Origin, long Owner, IWebFileFetcher Files, IWebFileRegistrar Registrar,
        IWebDocumentUrlSigner Signer);

    internal static async Task AttachGiftDataAsync(IMongoDatabase database, IEnumerable<TNftItem> items,
        GiftMedia? media = null)
    {
        var nftItems = items.ToArray();
        if (nftItems.Length == 0) return;
        // Array.Contains can bind to a span overload that MongoDB's LINQ evaluator cannot invoke.
        var f = Builders<UniqueStarGiftDocument>.Filter;
        var gifts = await database.GetCollection<UniqueStarGiftDocument>("unique-star-gifts")
            .Find(f.Eq(g => g.Burned, false) & f.In(g => g.NftAddress, nftItems.Select(n => n.Address)))
            .ToListAsync();
        var byAddress = gifts.ToDictionary(g => g.NftAddress!);
        await Parallel.ForEachAsync(nftItems, new ParallelOptions { MaxDegreeOfParallelism = 6 }, async (nft, ct) =>
        {
            if (!byAddress.TryGetValue(nft.Address, out var gift)) return;
            if (nft.Extra != null)
            {
                using var raw = JsonDocument.Parse(nft.Extra.Data);
                if (raw.RootElement.ValueKind == JsonValueKind.Object &&
                    raw.RootElement.TryGetProperty("gift_address", out var declared) &&
                    (declared.ValueKind != JsonValueKind.String || declared.GetString() != gift.NftAddress)) return;
            }
            // TON Center may return just the TEP-64 URI. Never fetch arbitrary NFT content.
            if (media != null && !string.IsNullOrEmpty(media.Origin) &&
                nft.ContentUrl?.Url is { } url && url.StartsWith(media.Origin + "/gift/", StringComparison.Ordinal))
            {
                var prefix = media.Origin + "/gift/";
                var series = WalletNetwork.IsMainnet ? "mainnet-v2-" : "testnet-v2-";
                if (nft.Index != gift.Num.ToString() ||
                    (url != prefix + gift.Slug + ".json" &&
                     url != $"{prefix}{series}{gift.GiftId}-{gift.Num}.json" &&
                     url != $"{prefix}testnet-{gift.GiftId}-{gift.Num}.json") ||
                    !System.Text.RegularExpressions.Regex.IsMatch(url[prefix.Length..], @"^[a-zA-Z0-9-]{1,100}\.json$") ||
                    !media.Files.IsAllowed(url)) return;
                var body = await media.Files.GetAsync(url, "application/json", ct);
                if (body == null || body.Bytes.Length > 65536) return;
                try
                {
                    using var data = JsonDocument.Parse(body.Bytes);
                    if (!await WalletNftMapper.MapGiftAsync(nft, data.RootElement, url[..^5], body.Bytes.Length, media, ct)) return;
                }
                catch (JsonException) { return; }
            }
            nft.Gift = UniqueStarGiftHelper.ToTl(gift);
        });
    }

    public Task<ITransactions> GetTransactions(IRequestInput input, RequestGetTransactions obj) =>
        History(input, new { offset = Offset(obj.Offset, obj.Limit), obj.Limit, obj.Inbound, obj.Outbound });

    public Task<ITransactions> GetTransactionsByIDs(IRequestInput input, RequestGetTransactionsByIDs obj) =>
        History(input, new { ids = obj.Id }, obj.Id.Count);

    public Task<ITransactions> GetTransactionsByMsgHash(IRequestInput input, RequestGetTransactionsByMsgHash obj) =>
        History(input, new { hashes = obj.MsgHash }, obj.MsgHash.Count);

    private async Task<ITransactions> History(IRequestInput input, object query, int count = 1)
    {
        Require(count is > 0 and <= 20, "LIMIT_INVALID");
        var current = await registry.Read();
        var wallet = Owned(current, input.UserId);
        var args = JsonSerializer.SerializeToNode(query, JsonSerializerOptions.Web)!.AsObject();
        args["address"] = wallet.Address;
        var data = await engine.Call("history", args);
        var users = new HashSet<long>();
        var channels = new HashSet<long>();
        var nftItems = new List<TNftItem>();
        var transactions = new TVector<IWalletTransaction>();
        foreach (var tx in data.GetProperty("items").EnumerateArray())
        {
            var nft = tx.TryGetProperty("nft", out var nftJson) ? WalletNftMapper.ToItem(nftJson) : null;
            if (nft != null) nftItems.Add(nft);
            transactions.Add(new TWalletTransaction
            {
                Id = tx.Text("id"), TxHash = tx.Text("hash"), Date = (int)tx.Number("date"), Fee = tx.Number("fee"),
                Amount = tx.GetProperty("incoming").GetBoolean() ? tx.Number("amount") : -tx.Number("amount"),
                Incoming = tx.GetProperty("incoming").GetBoolean(),
                Gasless = WalletTransactionMapper.Boolean(tx, "gasless"),
                CommentEncrypted = WalletTransactionMapper.Boolean(tx, "commentEncrypted"),
                Failed = WalletTransactionMapper.Boolean(tx, "failed"),
                KeyChange = WalletTransactionMapper.Boolean(tx, "keyChange"),
                SuspectedSpam = WalletTransactionMapper.Boolean(tx, "suspectedSpam"),
                Peer = WalletTransactionMapper.ToPeer(tx, current, users, channels),
                Comment = tx.Optional("comment"),
                Nft = nft
            });
        }
        await AttachGiftDataAsync(database, nftItems, new GiftMedia(giftIssuer.Origin, wallet.Owner, webFiles, webRegistrar, webSigner));
        var chats = channels.Count == 0 ? [] : await chatConverter.GetChannelListAsync(input, channels.ToList());
        return new TTransactions
        {
            Transactions = transactions, Balance = ((TWalletState)await State(wallet)).Balance,
            NextOffset = data.Optional("next"), Chats = new TVector<IChat>(chats),
            Users = new TVector<IUser>(await converter.GetUserListAsync(input, users.ToList(), false, false))
        };
    }
}
