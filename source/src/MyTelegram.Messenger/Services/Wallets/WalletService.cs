using MyTelegram.Messenger.Services.WebFiles;
using MyTelegram.Messenger.Services.StarGifts;
using System.Security.Cryptography;
using System.Text.Json;
using MyTelegram.Messenger.Services.Auth;
using MyTelegram.Messenger.Services.TwoFactor;
using MyTelegram.Schema.Wallet;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Services.Wallets;

public sealed partial class WalletService(WalletRegistry registry, WalletEngine engine,
    IConnectionMultiplexer redis, ITwoFactorService passwords, ISessionFreshnessChecker freshness,
    IAccessHashHelper2 hashes, IFromMessagePeerResolver resolver, IUserConverterService converter,
    IObjectMessageSender sender, IAppConfigHelper config, IIdGenerator idsGenerator,
    IQueryProcessor queries, ICommandBus commands, ILogger<WalletService> logger, Push.ApnsVerification verification,
    WaltLedger walt, MongoDB.Driver.IMongoDatabase database, IChatConverterService chatConverter,
    IGiftIssuer giftIssuer, IWebFileFetcher webFiles, IWebFileRegistrar webRegistrar, IWebDocumentUrlSigner webSigner) : ITransientDependency
{
    private static int Now => (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static string Token() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private IDatabase Cache => redis.GetDatabase();

    private static void Require(bool valid, string error = "WALLET_INVALID")
    {
        if (!valid) new RpcError(400, error).ThrowRpcError();
    }

    private static WalletBinding Owned(WalletRegistryAggregate state, long owner)
    {
        var wallet = state.Active(owner);
        Require(wallet != null, "WALLET_NOT_FOUND");
        return wallet!;
    }

    private static TUpdates Updates(IUpdate update) => new()
    {
        Users = [], Chats = [], Updates = new TVector<IUpdate>(update), Date = Now, Seq = 0
    };

    private async Task<long> Resolve(IRequestInput input, IInputUser user)
    {
        switch (user)
        {
            case TInputUserSelf: return input.UserId;
            case TInputUser u:
                await hashes.CheckAccessHashAsync(input, u.UserId, u.AccessHash, AccessHashType.User);
                return u.UserId;
            case TInputUserFromMessage from:
                return await resolver.ResolveUserIdAsync(input, from.Peer, from.MsgId, from.UserId);
            default:
                RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
                return 0;
        }
    }

    private async Task<IWalletState> State(WalletBinding? wallet)
    {
        if (wallet == null) return new TWalletStateEmpty();
        var chain = await engine.Call("account", new { wallet.Address, wallet.Anchor });
        return ToState(wallet, chain);
    }

    private static TWalletState ToState(WalletBinding wallet, JsonElement chain)
    {
        var key = chain.Text("publicKey");
        var backup = wallet.Backup != null && key == wallet.PublicKey;
        return new TWalletState
        {
            Address = wallet.Address, PublicKey = Convert.FromBase64String(key), Balance = chain.Number("balance"),
            BackupEnabled = backup, CanEnableBackup = !backup, CanExportPhrase = backup
        };
    }

    public async Task<IWalletState> GetState(IRequestInput input, RequestGetState _) =>
        await State((await registry.Read()).Active(input.UserId));

    private async Task<IWalletState> Notify(WalletBinding wallet, IWalletState? state = null)
    {
        state ??= await State(wallet);
        await sender.PushMessageToPeerAsync(new Peer(PeerType.User, wallet.Owner),
            Updates(new TUpdateWalletState { State = state }));
        return state;
    }

    public async Task<IUserAddresses> GetUserAddresses(IRequestInput input, RequestGetUserAddresses obj)
    {
        Require(obj.Id.Count + obj.Addresses.Count <= 100);
        var ids = new List<long>();
        foreach (var user in obj.Id) ids.Add(await Resolve(input, user));
        var current = await registry.Read();
        Owned(current, input.UserId);
        var selected = new List<WalletBinding>();
        var missing = new HashSet<long>();
        foreach (var id in ids.Distinct())
        {
            if (current.Active(id) is { } existing) selected.Add(existing);
            else if (obj.Force) missing.Add(id);
        }
        if (missing.Count > 0)
        {
            var source = Owned(current, input.UserId);
            Require((await State(source)) is TWalletState { Balance: > 0 }, "WALLET_BALANCE_TOO_LOW");
            var changes = await registry.Provision(current, await registry.Eligible(missing), CancellationToken.None);
            selected.AddRange(changes);
        }
        if (obj.Addresses.Count != 0)
        {
            var addresses = await engine.Call("normalize", new { obj.Addresses });
            foreach (var address in addresses.EnumerateArray())
                if (current.Accounts.TryGetValue(address.GetString()!, out var wallet)) selected.Add(wallet);
        }
        selected = selected.DistinctBy(x => x.Address).ToList();
        var resolved = new TVector<IWalletUserAddress>();
        if (selected.Count != 0)
        {
            var chain = await engine.Call("accounts", new { wallets = selected.Select(x => new { x.Address, x.Anchor }) });
            for (var i = 0; i < selected.Count; i++)
            {
                var binding = selected[i];
                var state = ToState(binding, chain[i]);
                if (missing.Contains(binding.Owner)) await Notify(binding, state);
                resolved.Add(new TWalletUserAddress { UserId = binding.Owner > 0 ? binding.Owner : null,
                    Address = binding.Address, PublicKey = state.PublicKey });
            }
        }
        var users = await converter.GetUserListAsync(input, selected.Select(x => x.Owner).Where(x => x > 0).Distinct().ToList(), false, false);
        return new TUserAddresses
        {
            Users = new TVector<IUser>(users),
            Addresses = resolved
        };
    }

    private async Task Authorize(IRequestInput input, IObject query, IInputCheckPasswordSRP? password)
    {
        await freshness.EnsureMatureAsync(input);
        await verification.RequireAsync(input, query);
        await CheckPasswordAsync(passwords, input.UserId, password);
    }

    internal static async Task CheckPasswordAsync(ITwoFactorService passwords, long userId, IInputCheckPasswordSRP? password)
    {
        if (!await passwords.HasPasswordAsync(userId)) return;
        // Android's wallet PasswordRequest first sends no proof. PASSWORD_MISSING
        // opens the prompt; PASSWORD_HASH_INVALID ends the operation immediately.
        if (password is null or TInputCheckPasswordEmpty)
            RpcErrors.RpcErrors400.PasswordMissing.ThrowRpcError();

        await passwords.RequireValidSrpAsync(userId, password);
    }

    private static string ChallengeKey(IRequestInput input) => $"{WalletNetwork.CachePrefix}:proof:{input.UserId}:{input.PermAuthKeyId}";

    public async Task<IProofChallenge> GetProofChallenge(IRequestInput input, RequestGetProofChallenge _)
    {
        var payload = Token();
        var domain = (await engine.Call("domain", new { })).Text("domain");
        await Cache.StringSetAsync(ChallengeKey(input), payload, TimeSpan.FromMinutes(3));
        return new TProofChallenge { Payload = payload, Domain = domain, Expires = Now + 180 };
    }

    private async Task Prove(IRequestInput input, WalletBinding wallet, ReadOnlyMemory<byte> publicKey, IWalletOwnershipProof? proof)
    {
        var payload = (string?)await Cache.StringGetDeleteAsync(ChallengeKey(input));
        Require(payload != null && proof is TWalletOwnershipProof && publicKey.Length == 32, "WALLET_PROOF_INVALID");
        var signed = (TWalletOwnershipProof)proof!;
        await engine.Call("proof", new { wallet.Address, wallet.Anchor, publicKey, payload, signed.Timestamp, signed.Signature });
    }

    public async Task<IWalletState> ReplaceWallet(IRequestInput input, RequestReplaceWallet obj)
    {
        await Authorize(input, obj, obj.Password);
        var current = await registry.Read();
        var old = current.Active(input.UserId);
        var changes = new List<WalletBinding>();
        WalletBinding active;
        if (obj.Wallet is TInputWalletImported imported)
        {
            var anchor = Convert.ToBase64String((imported.AnchorPublicKey ?? imported.PublicKey).Span);
            var target = current.Accounts.Values.SingleOrDefault(w => w.Anchor == anchor);
            Require(target != null, "WALLET_NOT_FOUND");
            await Prove(input, target!, imported.PublicKey, imported.Proof);
            if (target!.Owner == input.UserId) return await State(target);
            if (target.Owner != 0) changes.Add(await registry.Create(target.Owner));
            active = target with { Owner = input.UserId, PublicKey = Convert.ToBase64String(imported.PublicKey.Span),
                Backup = target.PublicKey == Convert.ToBase64String(imported.PublicKey.Span) ? target.Backup : null, Generation = Token() };
        }
        else
        {
            Require(obj.Wallet is TInputWalletNew && (old != null ||
                (WalletNetwork.IsMainnet && (await registry.Eligible([input.UserId])).Count == 1)), "WALLET_NOT_FOUND");
            active = await registry.Create(input.UserId);
        }
        if (old != null) changes.Add(old with { Owner = 0, Generation = Token() });
        changes.Add(active);
        await registry.Save(current, changes);
        foreach (var replacement in changes.Where(x => x.Owner != 0 && x.Owner != input.UserId))
            await Notify(replacement);
        return await Notify(active);
    }
}
