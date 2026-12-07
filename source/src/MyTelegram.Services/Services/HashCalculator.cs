namespace MyTelegram.Services.Services;

/// <summary>
/// https://corefork.telegram.org/api/offsets#hash-generation
/// </summary>
public class HashCalculator : IHashCalculator, ITransientDependency
{
    public long GetHash(IEnumerable<long> ids)
    {
        var hash = 0UL;
        foreach (var id in ids)
        {
            hash ^= hash >> 21;
            hash ^= hash << 35;
            hash ^= hash >> 4;
            hash += (ulong)id;
        }

        return (long)hash;
    }
}