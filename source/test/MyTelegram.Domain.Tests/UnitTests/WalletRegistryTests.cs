namespace MyTelegram.Domain.Tests.UnitTests;

public class WalletRegistryTests
{
    private static WalletBinding Wallet(string address, long owner) =>
        new(address, address, address, owner, "vault-" + address, "generation-" + address);

    [Fact]
    public void Migration_freezes_once_and_an_import_keeps_both_owners_and_the_detached_wallet()
    {
        var state = new WalletRegistryAggregate(WalletRegistryId.Testnet);
        state.StartWalletMigration([1, 2, 1]);
        var x = Wallet("X", 1);
        var y = Wallet("Y", 2);
        state.ChangeWalletBindings(state.Version, [x]);
        state.StartWalletMigration([1, 2, 3]);
        state.Pending!.Single().ShouldBe(2);
        state.ChangeWalletBindings(state.Version, [y]);
        state.Pending.ShouldBeEmpty();
        state.Active(3).ShouldBeNull();

        var previous = state.Version;
        state.ChangeWalletBindings(previous, [Wallet("Z", 1), y with { Owner = 0 }, x with { Owner = 2 }]);
        state.Active(1)!.Address.ShouldBe("Z");
        state.Active(2)!.Address.ShouldBe("X");
        state.Active(0).ShouldBeNull();
        state.Accounts["Y"].Backup.ShouldBe(y.Backup);
        Should.Throw<RpcException>(() => state.ChangeWalletBindings(previous, [Wallet("W", 3)]));
        state.ChangeWalletBindings(state.Version, [x with { Owner = 0 }, y]);
        state.Active(2).ShouldBe(y);
        state.Accounts["X"].Owner.ShouldBe(0);
    }

    [Fact]
    public void Rejects_owner_loss_duplicate_binding_and_anchor_substitution()
    {
        var state = new WalletRegistryAggregate(WalletRegistryId.Testnet);
        var x = Wallet("X", 1);
        state.ChangeWalletBindings(state.Version, [x]);
        Should.Throw<RpcException>(() => state.ChangeWalletBindings(state.Version, [x with { Owner = 2 }]));
        Should.Throw<RpcException>(() => state.ChangeWalletBindings(state.Version, [Wallet("Y", 1)]));
        Should.Throw<RpcException>(() => state.ChangeWalletBindings(state.Version, [x with { Anchor = "forged" }]));
        state.Active(1).ShouldBe(x);
        state.Active(2).ShouldBeNull();
    }

    [Fact]
    public void Bot_alias_limit_does_not_count_collectibles_or_allow_deleting_them()
    {
        List<UsernameItem> names = [new("primaryBot", true, false), new("rare", false, false)];
        var updated = UsernameListEditor.AddBotAlias(names, "extraBot", 1);
        Should.Throw<RpcException>(() => UsernameListEditor.AddBotAlias(updated, "thirdBot", 1));
        Should.Throw<RpcException>(() => UsernameListEditor.RemoveBotAlias(updated, "rare"));
        Should.Throw<RpcException>(() => UsernameListEditor.RemoveBotAlias(updated, "primaryBot"));
        var result = UsernameListEditor.RemoveBotAlias(updated, "EXTRABOT");
        result.Single(x => x.Active).Username.ShouldBe("primaryBot");
        result.Count.ShouldBe(2);
    }
}
