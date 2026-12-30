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
        var items = await LoadNftsAsync(wallet.Address, offset, obj.Limit);
        return new TNftItems { Items = items, NextOffset = items.Count == obj.Limit ? (offset + obj.Limit).ToString() : null };
    }

    private async Task<TVector<INftItem>> LoadNftsAsync(string address, int offset, int limit)
    {
        var result = await engine.Call("nfts", new { address, offset, limit });
        var items = new TVector<INftItem>();
        foreach (var nft in result.EnumerateArray())
        {
            var content = nft.GetProperty("content");
            var item = new TNftItem
            {
                Address = nft.Text("address"), OwnerAddress = nft.Text("owner_address"),
                Index = nft.GetProperty("index").ToString(), CollectionAddress = nft.Optional("collection_address"),
                Extra = new TDataJSON { Data = content.GetRawText() }
            };
            if (content.ValueKind == JsonValueKind.Object)
            {
                item.Name = content.Optional("name");
                item.Description = content.Optional("description");
                if (content.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Array)
                    item.Attributes = new TVector<INftAttribute>(attrs.EnumerateArray()
                        .Where(a => a.ValueKind == JsonValueKind.Object && a.Optional("trait_type") != null && a.TryGetProperty("value", out _))
                        .Select(a => new TNftAttribute { TraitType = a.Text("trait_type"), Value = a.GetProperty("value").ToString() }));
            }
            items.Add(item);
        }
        if (items.Count > 0 && !WalletNetwork.IsMainnet)
        {
            var addresses = items.Cast<TNftItem>().Select(n => n.Address).ToArray();
            var gifts = await database.GetCollection<UniqueStarGiftDocument>("unique-star-gifts")
                .Find(g => !g.Burned && g.NftAddress != null && addresses.Contains(g.NftAddress)).ToListAsync();
            var byAddress = gifts.ToDictionary(g => g.NftAddress!);
            foreach (var nft in items.Cast<TNftItem>())
                if (byAddress.TryGetValue(nft.Address, out var gift))
                    nft.Gift = UniqueStarGiftHelper.ToTl(gift);
        }
        return items;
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
        var transactions = new TVector<IWalletTransaction>();
        foreach (var tx in data.GetProperty("items").EnumerateArray())
        {
            var address = tx.Optional("peer");
            IWalletTransactionPeer peer = address == null ? new TWalletTransactionPeerUnsupported() :
                new TWalletTransactionPeerAddress { Address = address };
            if (address != null && current.Accounts.TryGetValue(address, out var other) && other.Owner > 0)
            {
                users.Add(other.Owner);
                peer = new TWalletTransactionPeerUser { UserId = other.Owner, Address = address };
            }
            transactions.Add(new TWalletTransaction
            {
                Id = tx.Text("id"), TxHash = tx.Text("hash"), Date = (int)tx.Number("date"), Fee = tx.Number("fee"),
                Amount = tx.GetProperty("incoming").GetBoolean() ? tx.Number("amount") : -tx.Number("amount"),
                Incoming = tx.GetProperty("incoming").GetBoolean(),
                CommentEncrypted = tx.TryGetProperty("commentEncrypted", out var encrypted) && encrypted.GetBoolean(),
                Failed = tx.GetProperty("failed").GetBoolean(), KeyChange = tx.GetProperty("keyChange").GetBoolean(),
                Peer = peer, Comment = tx.Optional("comment")
            });
        }
        return new TTransactions
        {
            Transactions = transactions, Balance = ((TWalletState)await State(wallet)).Balance,
            NextOffset = data.Optional("next"), Chats = [],
            Users = new TVector<IUser>(await converter.GetUserListAsync(input, users.ToList(), false, false))
        };
    }
}
