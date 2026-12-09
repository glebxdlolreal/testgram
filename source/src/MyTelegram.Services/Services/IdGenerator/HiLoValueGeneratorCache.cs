using System.Collections.Concurrent;

namespace MyTelegram.Services.Services.IdGenerator;

public class HiLoValueGeneratorCache(IHiLoStateBlockSizeHelper stateBlockSizeHelper) : IHiLoValueGeneratorCache, ISingletonDependency
{
    private readonly ConcurrentDictionary<IdType, ConcurrentDictionary<long, HiLoValueGeneratorState>> _states = new();
    //private readonly int DefaultBlockSize = 10000;

    public bool Exists(IdType idType, long key)
    {
        if (!_states.TryGetValue(idType, out var stateList))
        {
            return false;
        }

        return stateList.ContainsKey(key);
    }

    public HiLoValueGeneratorState GetOrAdd(IdType idType,
        long key)
    {
        var stateList = _states.GetOrAdd(idType, static _ => new ConcurrentDictionary<long, HiLoValueGeneratorState>());
        return stateList.GetOrAdd(key, _ => new HiLoValueGeneratorState(stateBlockSizeHelper.GetBlockSize(idType)));
    }

    public async Task<HiLoValueGeneratorState> GetOrAddAsync(IdType idType, long key, Func<Task<HiLoValueGeneratorState>> createStateFactory)
    {
        var stateList = _states.GetOrAdd(idType, static _ => new ConcurrentDictionary<long, HiLoValueGeneratorState>());
        if (stateList.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var created = await createStateFactory().ConfigureAwait(false);
        var winner = stateList.GetOrAdd(key, created);
        if (!ReferenceEquals(winner, created))
        {
            created.Dispose();
        }

        return winner;
    }
}