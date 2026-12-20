using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using MyTelegram.Messenger.Services.RpcFlood;
using MyTelegram.Schema;
using MyTelegram.Schema.Messages;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Tests.RpcFlood;

public class RpcFloodTests
{
    [Fact]
    public void Classifies_inner_method_and_excludes_transport_and_bots()
    {
        var nested = new RequestInitConnection
        {
            Query = new RequestInvokeAfterMsg
            {
                Query = new RequestInvokeWithTakeout { Query = new Schema.Messages.LayerN.RequestForwardMessages() }
            }
        };
        RpcFloodPolicy.Classify(42, nested).ShouldBe(RpcGroup.Send);
        RpcFloodPolicy.Classify(42, new RequestInvokeWithBusinessConnection { Query = new RequestEditMessage() })
            .ShouldBe(RpcGroup.Edit);
        RpcFloodPolicy.Classify(42, new Schema.Contacts.RequestSearch()).ShouldBe(RpcGroup.Search);
        RpcFloodPolicy.Classify(42, new Schema.Updates.RequestGetDifference()).ShouldBe(RpcGroup.Global);
        RpcFloodPolicy.Classify(42, new TMsgsAck()).ShouldBeNull();
        RpcFloodPolicy.Classify(0, nested).ShouldBeNull();
        RpcFloodPolicy.Classify(MyTelegramConsts.BotUserInitId, nested).ShouldBeNull();
    }

    [Fact]
    public async Task Redis_unavailable_does_not_fabricate_a_wait()
    {
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(r => r.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Throws(new TimeoutException());
        await Create(redis.Object, new()).CheckAsync(42, new RequestSearch());
        redis.VerifyAll();
    }

    [RedisFact]
    public async Task Two_workers_share_budget_without_charging_refusals()
    {
        var endpoint = Environment.GetEnvironmentVariable("TESTGRAM_TEST_REDIS")!;
        using var a = await ConnectionMultiplexer.ConnectAsync(endpoint);
        using var b = await ConnectionMultiplexer.ConnectAsync(endpoint);
        var options = new RpcFloodOptions
        {
            Global = new() { Capacity = 3, PeriodSeconds = 30 },
            Search = new() { Capacity = 2, PeriodSeconds = 6 }
        };
        var workers = new[] { Create(a, options), Create(b, options) };
        var user = Random.Shared.NextInt64(1, MyTelegramConsts.BotUserInitId - 1);
        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(async i =>
        {
            try
            {
                await workers[i % 2].CheckAsync(user, new RequestSearch());
                return true;
            }
            catch (RpcException ex)
            {
                ex.RpcError.ErrorCode.ShouldBe(420);
                ex.Message.ShouldBe("FLOOD_WAIT_3");
                return false;
            }
        }));
        results.Count(x => x).ShouldBe(2);
        await workers[0].CheckAsync(user + 1, new RequestSearch());
        await workers[1].CheckAsync(user, new RequestEditMessage());
        var denied = await Assert.ThrowsAsync<RpcException>(() => workers[0].CheckAsync(user, new RequestSearch()));
        denied.Message.ShouldBe("FLOOD_WAIT_10");
        var ttl = await a.GetDatabase().KeyTimeToLiveAsync($"rpc-flood:{{{user}}}:Search");
        ttl.ShouldNotBeNull().ShouldBeInRange(TimeSpan.Zero, TimeSpan.FromSeconds(6));
    }

    private static RedisRpcFloodLimiter Create(IConnectionMultiplexer redis, RpcFloodOptions options) =>
        new(redis, Microsoft.Extensions.Options.Options.Create(options), NullLogger<RedisRpcFloodLimiter>.Instance);

    private sealed class RedisFactAttribute : FactAttribute
    {
        public RedisFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TESTGRAM_TEST_REDIS")))
                Skip = "Set TESTGRAM_TEST_REDIS to an isolated Redis endpoint.";
        }
    }
}
