using MyTelegram.Messenger.Services.Feed;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Tests.Feed;

internal sealed class EmptyFeedSponsoredStore : IFeedSponsoredStore
{
    public int GetCalls { get; private set; }

    public Task<IReadOnlyCollection<ISponsoredMessage>> GetAsync(long userId, bool forYou, bool premium, int now, int max,
        CancellationToken cancellationToken = default)
    {
        GetCalls++;
        return Task.FromResult<IReadOnlyCollection<ISponsoredMessage>>([]);
    }

    public Task<bool> IsIssuedAsync(long userId, ReadOnlyMemory<byte> randomId, int now,
        CancellationToken cancellationToken = default) => Task.FromResult(false);

    public Task RecordReportAsync(long userId, ReadOnlyMemory<byte> randomId, string option, int now,
        CancellationToken cancellationToken = default) => Task.CompletedTask;
}
