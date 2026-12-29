using MyTelegram.Schema.Wallet;

namespace MyTelegram.Messenger.Services.Wallets;

public sealed partial class WalletService
{
    private static readonly int[] Holders = [1, 2, 3];

    public async Task<TVector<IHolderDc>> GetBackupHolderDcs(IRequestInput input, RequestGetBackupHolderDcs _)
    {
        Owned(await registry.Read(), input.UserId);
        var keys = await engine.Call("holders", new { });
        return new TVector<IHolderDc>(Holders.Select(dc => new THolderDc
            { Dc = dc, PublicKey = keys[dc - 1].GetBytesFromBase64() }));
    }

    public async Task<ISecretPhraseParts> ExportSecretPhrase(IRequestInput input, RequestExportSecretPhrase obj)
    {
        await Authorize(input, obj, obj.Password);
        var wallet = Owned(await registry.Read(), input.UserId);
        Require(wallet.Backup != null && (await State(wallet)) is TWalletState { CanExportPhrase: true }, "WALLET_BACKUP_MISSING");
        var token = Token();
        foreach (var dc in Holders)
            await Cache.StringSetAsync($"{WalletNetwork.CachePrefix}:export:{input.UserId}:{token}:{dc}", wallet.Generation, TimeSpan.FromMinutes(2));
        return new TSecretPhraseParts { Token = token, Dcs = new TVector<int>(Holders) };
    }

    public async Task<IEncryptedSecretPhrasePart> FetchEncryptedSecretPhrasePart(IRequestInput input,
        RequestFetchEncryptedSecretPhrasePart obj)
    {
        var wallet = Owned(await registry.Read(), input.UserId);
        Require(obj.Token.Length == 64 && obj.PublicKey.Length == 32 && Holders.Contains(input.DcId) && wallet.Backup != null);
        // DC authorizations have different auth keys. Bind all three fetches to the first ephemeral key instead.
        var prefix = $"{WalletNetwork.CachePrefix}:export:{input.UserId}:{obj.Token}";
        Require((string?)await Cache.StringGetDeleteAsync($"{prefix}:{input.DcId}") == wallet.Generation, "TOKEN_INVALID");
        var key = Convert.ToBase64String(obj.PublicKey.Span);
        await Cache.StringSetAsync(prefix, key, TimeSpan.FromMinutes(3), when: StackExchange.Redis.When.NotExists);
        Require((string?)await Cache.StringGetAsync(prefix) == key, "TOKEN_INVALID");
        var result = await engine.Call("export", new { wallet.Backup, obj.PublicKey, dc = input.DcId });
        return new TEncryptedSecretPhrasePart { Data = result.GetBytesFromBase64() };
    }

    public async Task<IWalletState> DisableBackup(IRequestInput input, RequestDisableBackup obj)
    {
        await Authorize(input, obj, obj.Password);
        return await UpdateBackup(input, obj.NewPublicKey, obj.Proof, null);
    }

    public Task<IWalletState> EnableBackup(IRequestInput input, RequestEnableBackup obj) =>
        UpdateBackup(input, obj.NewPublicKey, obj.Proof, obj.Parts);

    private async Task<IWalletState> UpdateBackup(IRequestInput input, ReadOnlyMemory<byte>? newKey,
        IWalletOwnershipProof? proof, TVector<ReadOnlyMemory<byte>>? parts)
    {
        var current = await registry.Read();
        var wallet = Owned(current, input.UserId);
        var key = newKey ?? Convert.FromBase64String(wallet.PublicKey);
        if (newKey != null || parts != null || proof != null)
            await Prove(input, wallet, key, proof);
        string? backup = null;
        if (parts != null)
        {
            Require(parts.Count == 3 && parts.All(x => x.Length == 288), "WALLET_BACKUP_INVALID");
            backup = (await engine.Call("store", new { parts })).Text("backup");
        }
        var updated = wallet with { PublicKey = Convert.ToBase64String(key.Span), Backup = backup, Generation = Token() };
        await registry.Save(current, [updated]);
        return await Notify(updated);
    }
}
