using System.Reflection;
using System.Text.Json;

namespace MyTelegram.LayerTranscoding.Schema;

public interface ITlLayerRegistry
{
    int CanonicalLayer { get; }
    int MinSupportedLayer { get; }
    int MaxSupportedLayer { get; }
    IReadOnlyList<int> ExactLayers { get; }
    TlLayerSchema CanonicalServerSchema { get; }
    bool IsValidLayer(int layer);
    int ResolveEffectiveLayer(int requestedLayer);
    TlLayerSchema GetSchema(int layer);
    bool TryResolveInvokeWithLayerLegacy(uint constructorId, out int layer);
}

public sealed class TlLayerRegistry : ITlLayerRegistry
{
    private const string EmbeddedResourceName = "MyTelegram.LayerTranscoding.Resources.tl-schemas-bundle.bin.gz";

    /// <summary>
    /// Historical layer-specific wrappers used in Layers 2..18 before generic invokeWithLayer#da9b0d0d (Layer 23+).
    /// </summary>
    public static readonly FrozenDictionary<uint, int> LegacyInvokeWithLayerConstructors =
        new Dictionary<uint, int>
        {
            [0x289dd1f6] = 2,   // invokeWithLayer2
            [0xb7475268] = 3,   // invokeWithLayer3
            [0x417a57ae] = 5,   // invokeWithLayer5
            [0x3a64d54d] = 6,   // invokeWithLayer6
            [0xa5be56d3] = 7,   // invokeWithLayer7
            [0xe9abd9fd] = 8,   // invokeWithLayer8
            [0x76715a63] = 9,   // invokeWithLayer9
            [0x39620c41] = 10,  // invokeWithLayer10
            [0xa6b88fdf] = 11,  // invokeWithLayer11
            [0xdda60d3c] = 12,  // invokeWithLayer12
            [0x427c8ea2] = 13,  // invokeWithLayer13
            [0x2b9b08fa] = 14,  // invokeWithLayer14
            [0xb4418b64] = 15,  // invokeWithLayer15
            [0xcf5f0987] = 16,  // invokeWithLayer16
            [0x50858a19] = 17,  // invokeWithLayer17
            [0x1c900537] = 18,  // invokeWithLayer18
        }.ToFrozenDictionary();

    private readonly TlDefinition[] _allDefs;
    private readonly FrozenDictionary<uint, TlDefinition> _historicalDefsById;
    private readonly FrozenDictionary<int, int[]> _layerDefIndices;
    private readonly int[] _sortedLayers;
    private readonly int[] _canonicalExtras;
    private readonly ConcurrentDictionary<int, TlLayerSchema> _schemaCache = new();

    public int CanonicalLayer { get; }
    public int MinSupportedLayer { get; }
    public int MaxSupportedLayer { get; }
    public IReadOnlyList<int> ExactLayers => _sortedLayers;
    public TlLayerSchema CanonicalServerSchema { get; }

    public TlLayerRegistry()
        : this(LoadEmbeddedBundle())
    {
    }

    private TlLayerRegistry(SchemaBundleDto bundle)
    {
        CanonicalLayer = bundle.CanonicalLayer;
        MinSupportedLayer = bundle.MinLayer;
        MaxSupportedLayer = bundle.MaxLayer;

        _allDefs = new TlDefinition[bundle.Defs.Length];
        for (var i = 0; i < bundle.Defs.Length; i++)
        {
            _allDefs[i] = TlSchemaParser.ParseTaggedLine(bundle.Defs[i]);
        }

        var map = new Dictionary<int, int[]>(bundle.Layers.Count);
        foreach (var kvp in bundle.Layers)
        {
            if (int.TryParse(kvp.Key, out var layerNum))
            {
                map[layerNum] = kvp.Value;
            }
        }

        // The bundled 228 snapshot predates the last three additions to the published layer.
        // Correct only this layer; in particular, 229 has a different ephemeral.editMessage.
        string[] release228 =
        [
            "T|updateEphemeralBotCallbackQuery#9b380762 query_id:long user_id:long peer:Peer msg_id:int data:bytes message:EphemeralMessage = Update;",
            "F|ephemeral.editMessage#13f250ee flags:# peer:InputPeer receiver_id:InputUser id:int message:flags.0?string media:flags.3?InputMedia entities:flags.1?Vector<MessageEntity> reply_markup:flags.2?ReplyMarkup = Updates;",
            "F|auth.cancelWebTokenAuthorization#490dada1 web_auth_token:string = Bool;",
        ];
        var first = _allDefs.Length;
        _allDefs = [.. _allDefs, .. release228.Select(TlSchemaParser.ParseTaggedLine)];
        map[228] = [.. map[228].Where(i => _allDefs[i].ConstructorId != 0x5b1ccb28),
            .. Enumerable.Range(first, release228.Length)];

        // Android 12.10.4 (7099) removed the preview passkey credential and
        // shipped a numeric webview-result RPC omitted by the archived snapshot.
        var webViewResult = TlSchemaParser.ParseTaggedLine(
            "F|messages.setWebViewResult#e41cd11d query_id:long result:InputBotInlineResult = Bool;");
        map[229] = [.. map[229].Where(i => _allDefs[i].ConstructorId != 0x5b1ccb28), _allDefs.Length];
        _allDefs = [.. _allDefs, webViewResult];

        // Android 13.1.0 (7236) ships this method outside the archived snapshot.
        var getShareTheme = _allDefs.Length;
        _allDefs = [.. _allDefs, TlSchemaParser.ParseTaggedLine(
            "F|messages.getShareTheme#761b1c73 peer:InputPeer = ShareTheme;")];
        map[232] = [.. map[232], getShareTheme];

        _layerDefIndices = map.ToFrozenDictionary();
        _sortedLayers = map.Keys.OrderBy(k => k).ToArray();
        _canonicalExtras = [.. bundle.CanonicalExtras ?? [], getShareTheme];

        // Build global cross-layer CID lookup ordered from lowest to highest layer so each CID maps
        // to its most complete definition (identical wire layout across layers, with any extra flag bits).
        var historicalById = new Dictionary<uint, TlDefinition>(_allDefs.Length);
        foreach (var layerNum in _sortedLayers)
        {
            foreach (var idx in _layerDefIndices[layerNum])
            {
                var def = _allDefs[idx];
                historicalById[def.ConstructorId] = def;
            }
        }

        foreach (var idx in _canonicalExtras)
        {
            var def = _allDefs[idx];
            historicalById[def.ConstructorId] = def;
        }

        _historicalDefsById = historicalById.ToFrozenDictionary();

        // Build canonical server schema (Layer 237, plus any configured canonicalExtras overrides).
        // Applying canonicalExtras last ensures name lookups prefer any explicit overrides while all IDs stay indexed in ById.
        var canonicalIndices = _layerDefIndices[CanonicalLayer];
        var canonicalDefs = new List<TlDefinition>(canonicalIndices.Length + _canonicalExtras.Length);
        foreach (var idx in canonicalIndices)
        {
            canonicalDefs.Add(_allDefs[idx]);
        }

        foreach (var idx in _canonicalExtras)
        {
            canonicalDefs.Add(_allDefs[idx]);
        }

        CanonicalServerSchema = new TlLayerSchema(CanonicalLayer, canonicalDefs, _historicalDefsById);
    }

    public bool IsValidLayer(int layer) => layer >= MinSupportedLayer && layer <= MaxSupportedLayer;

    public int ResolveEffectiveLayer(int requestedLayer)
    {
        if (!IsValidLayer(requestedLayer))
        {
            throw new ArgumentOutOfRangeException(
                nameof(requestedLayer),
                requestedLayer,
                $"Layer must be between {MinSupportedLayer} and {MaxSupportedLayer}.");
        }

        if (_layerDefIndices.ContainsKey(requestedLayer))
        {
            return requestedLayer;
        }

        // Unpublished intermediate Telegram layer number (e.g. 19..22, 24..45, 69, 94, 141, 157):
        // map to the nearest preceding published schema layer.
        var idx = Array.BinarySearch(_sortedLayers, requestedLayer);
        var lowerIdx = (~idx) - 1;
        return lowerIdx >= 0 ? _sortedLayers[lowerIdx] : _sortedLayers[0];
    }

    public TlLayerSchema GetSchema(int layer)
    {
        var effectiveLayer = ResolveEffectiveLayer(layer);
        return _schemaCache.GetOrAdd(effectiveLayer, BuildSchema);
    }

    public bool TryResolveInvokeWithLayerLegacy(uint constructorId, out int layer)
        => LegacyInvokeWithLayerConstructors.TryGetValue(constructorId, out layer);

    private TlLayerSchema BuildSchema(int effectiveLayer)
    {
        var indices = _layerDefIndices[effectiveLayer];
        var defs = new List<TlDefinition>(indices.Length + 2);
        var hasGenericInvokeWithLayer = false;
        var hasModernInitConnection = false;

        for (var i = 0; i < indices.Length; i++)
        {
            var d = _allDefs[indices[i]];
            defs.Add(d);
            if (d.ConstructorId == ObjectIdConsts.InvokeWithLayer) hasGenericInvokeWithLayer = true;
            if (d.ConstructorId == ObjectIdConsts.InitConnectionId) hasModernInitConnection = true;
        }

        // Allow modern invokeWithLayer#da9b0d0d / initConnection#c1cd5ea9 wrappers even when targeting Layers 2..22
        if (!hasGenericInvokeWithLayer && CanonicalServerSchema.TryGetById(ObjectIdConsts.InvokeWithLayer, out var invDef))
        {
            defs.Add(invDef);
        }

        if (!hasModernInitConnection && CanonicalServerSchema.TryGetById(ObjectIdConsts.InitConnectionId, out var initDef))
        {
            defs.Add(initDef);
        }

        return new TlLayerSchema(effectiveLayer, defs, _historicalDefsById);
    }

    private static SchemaBundleDto LoadEmbeddedBundle()
    {
        var asm = typeof(TlLayerRegistry).Assembly;
        using var stream = asm.GetManifestResourceStream(EmbeddedResourceName)
            ?? throw new InvalidOperationException($"Embedded TL schema bundle '{EmbeddedResourceName}' not found.");
        using var gz = new GZipStream(stream, CompressionMode.Decompress);
        var dto = JsonSerializer.Deserialize<SchemaBundleDto>(gz, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
        return dto ?? throw new InvalidOperationException("Failed to deserialize TL schema bundle.");
    }

    private sealed class SchemaBundleDto
    {
        public int CanonicalLayer { get; set; }
        public int MinLayer { get; set; }
        public int MaxLayer { get; set; }
        public string[] Defs { get; set; } = [];
        public Dictionary<string, int[]> Layers { get; set; } = new();
        public int[]? CanonicalExtras { get; set; }
    }
}
