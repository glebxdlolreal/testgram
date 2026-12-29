using System.Security.Cryptography;
using System.Text;
using Moq;
using MyTelegram.Abstractions;
using MyTelegram.Messenger.Services.Push;
using MyTelegram.Schema;
using MyTelegram.Schema.Wallet;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Tests;

public class ApnsVerificationTests
{
    [Fact]
    public async Task RetryIsBoundToSessionAndQueryAndCanRunOnlyOnce()
    {
        var redis = new Mock<IConnectionMultiplexer>();
        var db = new Mock<IDatabase>();
        redis.Setup(x => x.GetDatabase(-1, null)).Returns(db.Object);
        var check = new ApnsVerification(null!, null!, redis.Object);
        var input = new Mock<IRequestInput>();
        input.SetupGet(x => x.UserId).Returns(123);
        input.SetupGet(x => x.DeviceType).Returns(DeviceType.Ios);
        input.SetupGet(x => x.PermAuthKeyId).Returns(456);
        var request = new RequestInvokeWithApnsSecret
        {
            Nonce = new string('A', 32), Secret = new string('B', 64), Query = new RequestExportSecretPhrase()
        };
        int calls = 0;
        Task<IObject> Run() { calls++; return Task.FromResult<IObject>(new TBoolTrue()); }
        RedisKey? original = null;
        var consumed = false;
        db.Setup(x => x.StringGetDeleteAsync(It.IsAny<RedisKey>(), CommandFlags.None))
            .Returns((RedisKey key, CommandFlags _) =>
            {
                if (!original.HasValue) { original = key; return Task.FromResult(RedisValue.Null); }
                if (original.Value != key || consumed) return Task.FromResult(RedisValue.Null);
                consumed = true;
                return Task.FromResult((RedisValue)SHA256.HashData(Encoding.UTF8.GetBytes(request.Secret)));
            });
        Task<IObject> Retry() => check.ExecuteAsync(input.Object, request, Run);
        await Should.ThrowAsync<RpcException>(Retry);
        input.SetupGet(x => x.PermAuthKeyId).Returns(457);
        await Should.ThrowAsync<RpcException>(Retry);
        input.SetupGet(x => x.PermAuthKeyId).Returns(456);
        request.Query = new RequestDisableBackup();
        await Should.ThrowAsync<RpcException>(Retry);
        request.Query = new RequestExportSecretPhrase();
        await Retry();
        await Should.ThrowAsync<RpcException>(Retry);
        calls.ShouldBe(1);
    }
}
