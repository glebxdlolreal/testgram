using Microsoft.Extensions.Hosting;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.AccountDeletion;

namespace MyTelegram.Messenger.Services.Wallets;

public interface IWalletAvailability
{
    Task<bool> HasWalletAsync(long userId);
}

public sealed class WalletRegistry(IAggregateStore aggregates, ICommandBus bus, WalletEngine engine,
    IUserAppService users, IAccountDeletionService deletion) : IWalletAvailability, ITransientDependency
{
    public Task<WalletRegistryAggregate> Read() =>
        aggregates.LoadAsync<WalletRegistryAggregate, WalletRegistryId>(WalletNetwork.IsMainnet ? WalletRegistryId.Mainnet : WalletRegistryId.Testnet, CancellationToken.None);

    public async Task<bool> HasWalletAsync(long userId) => (await Read()).Active(userId) != null;

    public async Task<WalletBinding> Create(long owner)
    {
        var created = await engine.Call("create", new { });
        var key = created.Text("publicKey");
        return new WalletBinding(created.Text("address"), key, key, owner, created.Text("backup"), Guid.NewGuid().ToString("N"));
    }

    public async Task<List<WalletBinding>> Provision(WalletRegistryAggregate state, IEnumerable<long> ids,
        CancellationToken ct)
    {
        var changes = new List<WalletBinding>();
        try
        {
            foreach (var id in ids)
            {
                ct.ThrowIfCancellationRequested();
                changes.Add(await Create(id));
            }
        }
        catch
        {
            await DiscardNewBackups(state, changes);
            throw;
        }
        if (changes.Count > 0) await Save(state, changes);
        return changes;
    }

    private async Task DiscardNewBackups(WalletRegistryAggregate state, List<WalletBinding> changes)
    {
        foreach (var change in changes)
            if (change.Backup != null && state.Accounts.GetValueOrDefault(change.Address)?.Backup != change.Backup)
                await engine.Call("erase", new { change.Backup });
    }

    public async Task Save(WalletRegistryAggregate current, List<WalletBinding> changes)
    {
        try
        {
            await bus.PublishAsync(new ChangeWalletBindingsCommand(current.Id, current.Version, changes));
        }
        catch (RpcException ex) when (ex.RpcError.Message == "WALLET_STATE_CHANGED")
        {
            // Only an explicit pre-commit rejection is safe to clean up. A timeout may have committed.
            await DiscardNewBackups(current, changes);
            throw;
        }
        foreach (var change in changes)
        {
            if (!current.Accounts.TryGetValue(change.Address, out var old)) continue;
            if (old.Backup != null && old.Backup != change.Backup)
                await engine.Call("erase", new { old.Backup });
            if (old.Generation != change.Generation)
                await engine.Call("revoke", new { old.Generation });
        }
    }

    public async Task<List<long>> Eligible(IEnumerable<long> ids)
    {
        var result = new List<long>();
        foreach (var batch in ids.Distinct().Chunk(200))
            result.AddRange((await users.GetListAsync(batch)).Where(x => x.IsDeleted != true &&
                !deletion.IsProtectedFromDeletion(x)).Select(x => x.UserId));
        return result;
    }
}

// Freeze the eligible population before provisioning. Restarting resumes only the remaining snapshot.
public sealed class WalletMigration(IAppConfigHelper config, WalletRegistry registry, IMongoDatabase db,
    ICommandBus commands, ILogger<WalletMigration> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!config.GetBoolValue("wallet_available", false)) return;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var state = await registry.Read();
                if (state.Pending == null)
                {
                    var docs = await db.GetCollection<BsonDocument>("eventflow-userreadmodel")
                        .Find(Builders<BsonDocument>.Filter.Exists("UserId"))
                        .Project(Builders<BsonDocument>.Projection.Include("UserId")).ToListAsync(ct);
                    var ids = await registry.Eligible(docs.Select(d => d["UserId"].ToInt64()));
                    await commands.PublishAsync(new StartWalletMigrationCommand(state.Id, ids), ct);
                    continue;
                }
                if (state.Pending.Count == 0) return;
                await registry.Provision(state, state.Pending.Take(25), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Testnet wallet migration paused ({Error})", ex.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }
        }
    }
}
