using MyTelegram.Messenger.Services.Wallets;

namespace MyTelegram.Messenger.Tests;

public class WalletNetworkTests
{
    [Fact]
    public async Task MainnetScopeDoesNotAffectConcurrentLegacyRequests()
    {
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mainnet = WalletNetwork.RunMainnet(async () =>
        {
            WalletNetwork.CachePrefix.ShouldBe("wallet:mainnet");
            await resume.Task;
            return WalletNetwork.CachePrefix;
        });

        WalletNetwork.IsMainnet.ShouldBeFalse();
        WalletNetwork.CachePrefix.ShouldBe("wallet");
        resume.SetResult();
        (await mainnet).ShouldBe("wallet:mainnet");
        WalletNetwork.CachePrefix.ShouldBe("wallet");
    }
}
