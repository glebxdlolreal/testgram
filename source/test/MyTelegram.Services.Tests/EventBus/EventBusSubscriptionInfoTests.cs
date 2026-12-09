using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyTelegram.EventBus;
using MyTelegram.EventBus.Extensions;
using Xunit;

namespace MyTelegram.Services.Tests.EventBus;

public sealed class EventBusSubscriptionInfoTests
{
    private sealed record SampleEvent(string Value);

    private sealed class FirstHandler(List<string> log) : IEventHandler<SampleEvent>
    {
        public Task HandleEventAsync(SampleEvent eventData)
        {
            log.Add($"first:{eventData.Value}");
            return Task.CompletedTask;
        }
    }

    private sealed class SecondHandler(List<string> log) : IEventHandler<SampleEvent>
    {
        public Task HandleEventAsync(SampleEvent eventData)
        {
            log.Add($"second:{eventData.Value}");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Multiple_subscriptions_for_same_event_invoke_each_distinct_handler_once()
    {
        var log = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton(log);
        services.AddSubscription<SampleEvent, FirstHandler>();
        services.AddSubscription<SampleEvent, SecondHandler>();

        using var provider = services.BuildServiceProvider();
        var info = provider.GetRequiredService<IOptions<EventBusSubscriptionInfo>>().Value;

        Assert.True(info.TryGetHandlers(typeof(SampleEvent), out var handlers));
        Assert.NotNull(handlers);
        Assert.Equal(2, handlers!.Count);

        var evt = new SampleEvent("ping");
        foreach (var h in handlers)
        {
            await h(evt, provider);
        }

        Assert.Equal(["first:ping", "second:ping"], log);
    }
}
