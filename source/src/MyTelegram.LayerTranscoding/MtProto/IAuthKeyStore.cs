namespace MyTelegram.LayerTranscoding.MtProto;

public readonly record struct AuthKeyLookupResult(byte[]? KeyData, bool IsAuthoritativeMiss);

public interface IAuthKeyStore
{
    ValueTask<byte[]?> GetAuthKeyAsync(long authKeyId, CancellationToken cancellationToken = default);
    ValueTask SetAuthKeyAsync(long authKeyId, byte[] authKeyData, bool isPermanent, CancellationToken cancellationToken = default);

    async ValueTask<AuthKeyLookupResult> ResolveAuthKeyAsync(long authKeyId, CancellationToken cancellationToken = default)
    {
        var key = await GetAuthKeyAsync(authKeyId, cancellationToken).ConfigureAwait(false);
        return new AuthKeyLookupResult(key, IsAuthoritativeMiss: false);
    }
}

public interface ISessionLayerStore
{
    ValueTask<int?> GetLayerAsync(long authKeyId, long sessionId, CancellationToken cancellationToken = default);
    ValueTask SetLayerAsync(long authKeyId, long sessionId, int layer, bool isMtProto1 = false, CancellationToken cancellationToken = default);
    bool MayRequireEgressTranscoding(long authKeyId);
    ValueTask<bool> MayRequireEgressTranscodingAsync(long authKeyId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(MayRequireEgressTranscoding(authKeyId));
    bool IsMtProto1Session(long authKeyId, long sessionId);
    void MarkNeedsEgressInterception(long authKeyId);
}

public sealed class InMemoryAuthKeyStore : IAuthKeyStore
{
    private readonly ConcurrentDictionary<long, byte[]> _keys = new();

    public ValueTask<byte[]?> GetAuthKeyAsync(long authKeyId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_keys.TryGetValue(authKeyId, out var key) ? key : null);

    public ValueTask SetAuthKeyAsync(long authKeyId, byte[] authKeyData, bool isPermanent, CancellationToken cancellationToken = default)
    {
        _keys[authKeyId] = authKeyData;
        return ValueTask.CompletedTask;
    }
}

public sealed class InMemorySessionLayerStore(int canonicalLayer = 224) : ISessionLayerStore
{
    private readonly ConcurrentDictionary<(long AuthKeyId, long SessionId), int> _sessionLayers = new();
    private readonly ConcurrentDictionary<long, int> _authKeyLayers = new();
    private readonly ConcurrentDictionary<long, byte> _needsEgress = new();
    private readonly ConcurrentDictionary<(long AuthKeyId, long SessionId), byte> _mtProto1Sessions = new();

    public ValueTask<int?> GetLayerAsync(long authKeyId, long sessionId, CancellationToken cancellationToken = default)
    {
        if (sessionId != 0 && _sessionLayers.TryGetValue((authKeyId, sessionId), out var sidLayer))
        {
            return ValueTask.FromResult<int?>(sidLayer);
        }

        if (_authKeyLayers.TryGetValue(authKeyId, out var akLayer))
        {
            return ValueTask.FromResult<int?>(akLayer);
        }

        return ValueTask.FromResult<int?>(null);
    }

    public ValueTask SetLayerAsync(long authKeyId, long sessionId, int layer, bool isMtProto1 = false, CancellationToken cancellationToken = default)
    {
        if (_authKeyLayers.TryGetValue(authKeyId, out var prevLayer) && prevLayer != layer)
        {
            foreach (var k in _sessionLayers.Keys)
            {
                if (k.AuthKeyId == authKeyId)
                {
                    _sessionLayers.TryRemove(k, out _);
                }
            }
        }

        if (sessionId != 0)
        {
            _sessionLayers[(authKeyId, sessionId)] = layer;
            if (isMtProto1)
            {
                _mtProto1Sessions[(authKeyId, sessionId)] = 1;
            }
        }

        _authKeyLayers[authKeyId] = layer;
        if (layer != canonicalLayer || isMtProto1)
        {
            _needsEgress[authKeyId] = 1;
        }

        return ValueTask.CompletedTask;
    }

    public bool MayRequireEgressTranscoding(long authKeyId) => _needsEgress.ContainsKey(authKeyId);

    public ValueTask<bool> MayRequireEgressTranscodingAsync(long authKeyId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(MayRequireEgressTranscoding(authKeyId));

    public bool IsMtProto1Session(long authKeyId, long sessionId)
        => _mtProto1Sessions.ContainsKey((authKeyId, sessionId));

    public void MarkNeedsEgressInterception(long authKeyId) => _needsEgress[authKeyId] = 1;
}
