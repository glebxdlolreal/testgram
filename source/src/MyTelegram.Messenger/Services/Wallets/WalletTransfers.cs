using System.Security.Cryptography;
using System.Text.Json;
using JsonSerializer = System.Text.Json.JsonSerializer;
using Microsoft.Extensions.Hosting;
using MyTelegram.Schema.Wallet;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Services.Wallets;

internal record WalletReceipt(long Sender, long Recipient, string Source, string? Destination, long RandomId,
    string Digest, string Hash, long Amount, long Date);

public sealed partial class WalletService
{
    private static string Queue => WalletNetwork.CachePrefix + ":confirmations";

    public async Task<IUpdates> SendTransfer(IRequestInput input, RequestSendTransfer obj)
    {
        Require(obj.DataGasless == null, "WALLET_GASLESS_UNAVAILABLE");
        Require(obj.DataNormal.Length is > 0 and <= 65536 && obj.RandomId != 0);
        var target = obj.UserId is TInputUserEmpty ? 0 : await Resolve(input, obj.UserId);
        var digest = Convert.ToHexString(SHA256.HashData(obj.DataNormal.Span));
        var key = $"{WalletNetwork.CachePrefix}:transfer:{input.UserId}:{obj.RandomId}";
        var lease = "pending:" + Token();
        if (!await Cache.StringSetAsync(key, lease, TimeSpan.FromMinutes(2), when: When.NotExists))
        {
            var json = (string?)await Cache.StringGetAsync(key);
            Require(json != null && !json.StartsWith("pending:", StringComparison.Ordinal), "WALLET_TRANSFER_PENDING");
            var previous = JsonSerializer.Deserialize<WalletReceipt>(json!)!;
            Require(previous.Digest == digest && previous.Recipient == target, "RANDOM_ID_DUPLICATE");
            return Sent(previous);
        }
        WalletReceipt receipt;
        try
        {
            var state = await registry.Read();
            var wallet = Owned(state, input.UserId);
            var recipient = target == 0 ? null : Owned(state, target).Address;
            var result = await engine.Call("broadcast", new
            {
                wallet.Address, wallet.Anchor, obj.DataNormal, recipient,
                minimum = config.GetInt32Value("wallet_transfer_min_nanos", 100000000)
            });
            receipt = new WalletReceipt(input.UserId, target, wallet.Address, recipient, obj.RandomId, digest,
                result.Text("msgHash"), result.Number("amount"), Now);
        }
        catch (RpcException ex) when (ex.RpcError.ErrorCode == 400)
        {
            await Cache.LockReleaseAsync(key, lease);
            throw;
        }
        var tx = Cache.CreateTransaction();
        tx.AddCondition(Condition.StringEqual(key, lease));
        _ = tx.StringSetAsync(key, JsonSerializer.Serialize(receipt), TimeSpan.FromDays(30));
        _ = tx.SortedSetAddAsync(Queue, key, Now + 5);
        Require(await tx.ExecuteAsync(), "WALLET_TRANSFER_PENDING");
        return Sent(receipt);
    }

    private static TUpdates Sent(WalletReceipt receipt) =>
        Updates(new TUpdateSentWalletTransaction { MsgHash = receipt.Hash });

    internal async Task ConfirmTransfers(IMessageAppService messages)
    {
        foreach (var entry in await Cache.SortedSetRangeByScoreWithScoresAsync(Queue, stop: Now, take: 10))
        {
            // Move the next attempt past the current batch atomically. Slow indexing must
            // not leave ten pending receipts at the front of the queue indefinitely.
            var member = entry.Element;
            var claim = Cache.CreateTransaction();
            claim.AddCondition(Condition.SortedSetEqual(Queue, member, entry.Score));
            _ = claim.SortedSetAddAsync(Queue, member, Now + 60);
            if (!await claim.ExecuteAsync()) continue;
            var key = member.ToString();
            var json = (string?)await Cache.StringGetAsync(key);
            if (json == null) { await Cache.SortedSetRemoveAsync(Queue, member); continue; }
            var receipt = JsonSerializer.Deserialize<WalletReceipt>(json)!;
            var result = await engine.Call("history", new { address = receipt.Source, hashes = new[] { receipt.Hash } });
            var items = result.GetProperty("items");
            if (items.GetArrayLength() == 0 && Now - receipt.Date < 86400) continue;
            var current = await registry.Read();
            if (items.GetArrayLength() > 0 && receipt.Recipient > 0)
            {
                var tx = items[0];
                if (!tx.GetProperty("failed").GetBoolean() && tx.Optional("peer") == receipt.Destination &&
                    tx.Number("amount") == receipt.Amount)
                {
                    // The outgoing and incoming transactions have different logical times and hashes.
                    // A sender-side success alone does not prove the internal message arrived.
                    var delivered = await engine.Call("history", new { address = receipt.Destination,
                        hashes = new[] { tx.Text("deliveryHash") } });
                    var incoming = delivered.GetProperty("items").EnumerateArray().FirstOrDefault(x =>
                        x.GetProperty("incoming").GetBoolean() && x.Optional("peer") == receipt.Source);
                    if (incoming.ValueKind == JsonValueKind.Undefined && Now - receipt.Date < 86400) continue;
                    if (incoming.ValueKind == JsonValueKind.Object && !incoming.GetProperty("failed").GetBoolean() &&
                        incoming.Number("amount") == receipt.Amount)
                    {
                        await SendConfirmation(messages, receipt, tx, incoming);
                    }
                }
            }
            await Cache.SortedSetRemoveAsync(Queue, member);
            foreach (var address in new[] { receipt.Source, receipt.Destination }.Distinct())
                if (address != null && current.Accounts.TryGetValue(address, out var wallet) && wallet.Owner > 0)
                    await Notify(wallet);
        }
    }

    private static async Task SendConfirmation(IMessageAppService messages, WalletReceipt receipt, JsonElement tx,
        JsonElement incoming)
    {
        var request = RequestInfo.Empty with { UserId = receipt.Sender, RequestId = Guid.NewGuid(),
            IsSubRequest = true, Date = Now };
        TMessageActionGramTransfer Action(JsonElement transaction) => new()
        {
            Amount = receipt.Amount, PeerAddress = transaction.Text("peer"),
            TransactionId = transaction.Text("id"), Comment = transaction.Optional("comment"),
            CommentEncrypted = transaction.TryGetProperty("commentEncrypted", out var encrypted) && encrypted.GetBoolean()
        };
        await messages.SendMessageAsync([new SendMessageInput(request, receipt.Sender,
            new Peer(PeerType.User, receipt.Recipient), string.Empty, receipt.RandomId,
            sendMessageType: SendMessageType.MessageService, messageType: MessageType.Text,
            messageAction: Action(tx)) { InboxAction = Action(incoming) }]);
    }
}

public sealed class WalletConfirmations(WalletService service, IMessageAppService messages, IAppConfigHelper config, ILogger<WalletConfirmations> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var testnet = config.GetBoolValue("wallet_available", false);
        var mainnet = config.GetBoolValue(WalletNetwork.Feature, false);
        if (!testnet && !mainnet) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(ct))
        {
            Task testnetWork = testnet ? ProcessNetwork("testnet") : Task.CompletedTask;
            Task mainnetWork = mainnet ? WalletNetwork.RunMainnet(async () =>
            {
                await ProcessNetwork("mainnet");
                return true;
            }) : Task.CompletedTask;
            await Task.WhenAll(testnetWork, mainnetWork);
        }
    }

    private async Task ProcessNetwork(string network)
    {
        try { await service.NotifyConnectRequests(messages); }
        catch (Exception ex) { log.LogWarning("{Network} wallet notification delayed ({Error})", network, ex.GetType().Name); }
        try { await service.ConfirmTransfers(messages); }
        catch (Exception ex) { log.LogWarning("{Network} wallet confirmation delayed ({Error})", network, ex.GetType().Name); }
    }
}
