using System.Collections.Concurrent;
using System.Text;
using EventFlow.Exceptions;

namespace MyTelegram.EventFlow;

public class MyInMemoryEventPersistence(ILogger<MyInMemoryEventPersistence> logger)
    : IInMemoryEventPersistence, IDisposable
{
    private const int StreamExpirationSeconds = 600;
    private const int CleanupCommitInterval = 1024;

    private readonly ConcurrentDictionary<string, EventStream> _eventStore = new();
    private long _globalSequenceNumber;
    private long _commitCounter;

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }

    public Task<IReadOnlyCollection<ICommittedDomainEvent>> CommitEventsAsync(
        IIdentity id,
        IReadOnlyCollection<SerializedEvent> serializedEvents,
        CancellationToken cancellationToken)
    {
        if (serializedEvents.Count == 0)
        {
            return Task.FromResult<IReadOnlyCollection<ICommittedDomainEvent>>([]);
        }

        var newCommittedDomainEvents = new List<InMemoryCommittedDomainEvent>(serializedEvents.Count);
        while (true)
        {
            var stream = _eventStore.GetOrAdd(id.Value, static _ => new EventStream());
            lock (stream.SyncLock)
            {
                if (stream.Removed)
                {
                    continue;
                }

                var expectedVersion = serializedEvents.First().AggregateSequenceNumber - 1;
                if (stream.Version != expectedVersion)
                {
                    throw new OptimisticConcurrencyException(string.Empty);
                }

                foreach (var e in serializedEvents)
                {
                    var committedDomainEvent = new InMemoryCommittedDomainEvent
                    {
                        AggregateId = id.Value,
                        AggregateName = e.Metadata[MetadataKeys.AggregateName],
                        AggregateSequenceNumber = e.AggregateSequenceNumber,
                        Data = e.SerializedData,
                        Metadata = e.SerializedMetadata,
                        GlobalSequenceNumber = Interlocked.Increment(ref _globalSequenceNumber)
                    };
                    logger.LogTrace("Committing event {CommittedEvent}", committedDomainEvent);
                    newCommittedDomainEvents.Add(committedDomainEvent);
                    stream.Version = e.AggregateSequenceNumber;
                }

                stream.Events.AddRange(newCommittedDomainEvents);
                Volatile.Write(ref stream.ExpiresAt, DateTimeOffset.UtcNow.AddSeconds(StreamExpirationSeconds).ToUnixTimeSeconds());
                break;
            }
        }

        if ((Interlocked.Increment(ref _commitCounter) & (CleanupCommitInterval - 1)) == 0)
        {
            RemoveExpiredStreams();
        }

        return Task.FromResult<IReadOnlyCollection<ICommittedDomainEvent>>(newCommittedDomainEvents);
    }

    public Task<IReadOnlyCollection<ICommittedDomainEvent>> LoadCommittedEventsAsync(
        IIdentity id,
        int fromEventSequenceNumber,
        int toEventSequenceNumber,
        CancellationToken cancellationToken)
    {
        if (!_eventStore.TryGetValue(id.Value, out var stream))
        {
            return Task.FromResult<IReadOnlyCollection<ICommittedDomainEvent>>([]);
        }

        lock (stream.SyncLock)
        {
            var result = stream.Events
                .Where(e => e.AggregateSequenceNumber >= fromEventSequenceNumber &&
                            e.AggregateSequenceNumber <= toEventSequenceNumber)
                .Cast<ICommittedDomainEvent>()
                .ToList();
            return Task.FromResult<IReadOnlyCollection<ICommittedDomainEvent>>(result);
        }
    }

    public Task DeleteEventsAsync(IIdentity id,
        CancellationToken cancellationToken)
    {
        if (_eventStore.TryRemove(id.Value, out var stream))
        {
            int count;
            lock (stream.SyncLock)
            {
                stream.Removed = true;
                count = stream.Events.Count;
            }

            logger.LogTrace(
                "Deleted entity with ID {Id} by deleting all of its {EventCount} events",
                id,
                count);
        }

        return Task.CompletedTask;
    }

    public Task<AllCommittedEventsPage> LoadAllCommittedEvents(
        GlobalPosition globalPosition,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var startPosition = globalPosition.IsStart
            ? 0
            : long.Parse(globalPosition.Value);

        var snapshot = new List<InMemoryCommittedDomainEvent>();
        foreach (var stream in _eventStore.Values)
        {
            lock (stream.SyncLock)
            {
                foreach (var e in stream.Events)
                {
                    if (e.GlobalSequenceNumber >= startPosition)
                    {
                        snapshot.Add(e);
                    }
                }
            }
        }

        var committedDomainEvents = snapshot
            .OrderBy(e => e.GlobalSequenceNumber)
            .Take(pageSize)
            .ToList();

        var nextPosition = committedDomainEvents.Count > 0
            ? committedDomainEvents.Max(e => e.GlobalSequenceNumber) + 1
            : startPosition;

        return Task.FromResult(new AllCommittedEventsPage(new GlobalPosition(nextPosition.ToString()),
            committedDomainEvents));
    }

    public Task<IReadOnlyCollection<ICommittedDomainEvent>> LoadCommittedEventsAsync(
        IIdentity id,
        int fromEventSequenceNumber,
        CancellationToken cancellationToken)
    {
        if (!_eventStore.TryGetValue(id.Value, out var stream))
        {
            return Task.FromResult<IReadOnlyCollection<ICommittedDomainEvent>>([]);
        }

        lock (stream.SyncLock)
        {
            IReadOnlyCollection<ICommittedDomainEvent> result = fromEventSequenceNumber <= 1
                ? stream.Events.Cast<ICommittedDomainEvent>().ToArray()
                : stream.Events.Where(e => e.AggregateSequenceNumber >= fromEventSequenceNumber)
                    .Cast<ICommittedDomainEvent>()
                    .ToList();
            return Task.FromResult(result);
        }
    }

    private void RemoveExpiredStreams()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var kv in _eventStore)
        {
            var stream = kv.Value;
            if (Volatile.Read(ref stream.ExpiresAt) > now)
            {
                continue;
            }

            lock (stream.SyncLock)
            {
                if (stream.ExpiresAt <= now && _eventStore.TryRemove(kv))
                {
                    stream.Removed = true;
                }
            }
        }
    }

    private sealed class EventStream
    {
        public readonly object SyncLock = new();
        public readonly List<InMemoryCommittedDomainEvent> Events = new();
        public long ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(StreamExpirationSeconds).ToUnixTimeSeconds();
        public int Version;
        public bool Removed;
    }

    private class InMemoryCommittedDomainEvent : ICommittedDomainEvent
    {
        public string AggregateName { private get; init; } = default!;
        public long GlobalSequenceNumber { get; init; }
        public string AggregateId { get; init; } = default!;
        public int AggregateSequenceNumber { get; init; }
        public string Data { get; init; } = default!;
        public string Metadata { get; init; } = default!;

        private static string PrettifyJson(string json)
        {
            return json;
        }

        public override string ToString()
        {
            return new StringBuilder()
                .AppendLineFormat("{0} v{1} ==================================",
                    AggregateName,
                    AggregateSequenceNumber)
                .AppendLine(PrettifyJson(Metadata))
                .AppendLine("---------------------------------")
                .AppendLine(PrettifyJson(Data))
                .Append("---------------------------------")
                .ToString();
        }
    }
}
