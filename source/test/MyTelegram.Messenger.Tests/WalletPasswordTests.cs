using Moq;
using MyTelegram.Messenger.Services.TwoFactor;
using MyTelegram.Messenger.Services.Wallets;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Tests;

public class WalletPasswordTests
{
    private const long Caller = 123;
    private readonly Mock<ITwoFactorService> _passwords = new(MockBehavior.Strict);

    [Fact]
    public async Task WalletPromptsBeforeVerifyingAndAcceptsTheRetry()
    {
        _passwords.Setup(p => p.HasPasswordAsync(Caller)).ReturnsAsync(true);
        foreach (var first in new IInputCheckPasswordSRP?[] { null, new TInputCheckPasswordEmpty() })
        {
            var error = await Should.ThrowAsync<RpcException>(() =>
                WalletService.CheckPasswordAsync(_passwords.Object, Caller, first));
            error.RpcError.Message.ShouldBe("PASSWORD_MISSING");
        }

        var retry = new TInputCheckPasswordSRP { SrpId = 42, A = new byte[256], M1 = new byte[32] };
        _passwords.Setup(p => p.GetUserIdBySrpIdAsync(42)).ReturnsAsync(Caller);
        _passwords.Setup(p => p.VerifySrpAsync(Caller, 42, It.IsAny<byte[]>(), It.IsAny<byte[]>())).ReturnsAsync(true);
        await WalletService.CheckPasswordAsync(_passwords.Object, Caller, retry);
        _passwords.VerifyAll();
    }

    [Theory]
    [InlineData(null, "SRP_ID_INVALID")]
    [InlineData(456L, "SRP_ID_INVALID")]
    [InlineData(Caller, "PASSWORD_HASH_INVALID")]
    public async Task RetryRejectsExpiredForeignAndIncorrectProofs(long? owner, string expected)
    {
        _passwords.Setup(p => p.HasPasswordAsync(Caller)).ReturnsAsync(true);
        _passwords.Setup(p => p.GetUserIdBySrpIdAsync(42)).ReturnsAsync(owner);
        var proof = new TInputCheckPasswordSRP { SrpId = 42, A = new byte[256], M1 = new byte[32] };
        if (owner == Caller)
            _passwords.Setup(p => p.VerifySrpAsync(Caller, 42, It.IsAny<byte[]>(), It.IsAny<byte[]>())).ReturnsAsync(false);
        var error = await Should.ThrowAsync<RpcException>(() =>
            WalletService.CheckPasswordAsync(_passwords.Object, Caller, proof));
        error.RpcError.Message.ShouldBe(expected);
    }

    [Fact]
    public async Task AccountWithoutTwoFactorDoesNotNeedAPasswordPrompt()
    {
        _passwords.Setup(p => p.HasPasswordAsync(Caller)).ReturnsAsync(false);
        await WalletService.CheckPasswordAsync(_passwords.Object, Caller, null);
        _passwords.VerifyAll();
    }
}
