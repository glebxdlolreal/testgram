namespace MyTelegram.LayerTranscoding.Schema;

public sealed record TlParam(
    string Name,
    string RawType,
    string BaseType,
    bool IsVector,
    bool IsBareVector,
    bool IsOptional,
    string? FlagField,
    int FlagBit,
    bool IsFlagTrue,
    bool IsFlagsMask,
    bool IsGenericQuery)
{
    public bool IsPrimitive => BaseType is "int" or "long" or "double" or "string" or "bytes" or "int128" or "int256" or "#" or "true";
}

public sealed record TlFlagGroup(
    string FlagField,
    int FlagBit,
    TlParam[] Params,
    bool HasNonTrueParam);

public sealed class TlDefinition
{
    public uint ConstructorId { get; }
    public string Name { get; }
    public bool IsFunction { get; }
    public string ReturnType { get; }
    public bool ReturnIsVector { get; }
    public bool ReturnIsBareVector { get; }
    public string ReturnElementType { get; }
    public TlParam[] Params { get; }
    public TlFlagGroup[] FlagGroups { get; }
    public FrozenDictionary<string, TlParam> ParamsByName { get; }
    public bool HasGenericQuery { get; }

    public TlDefinition(
        uint constructorId,
        string name,
        bool isFunction,
        string returnType,
        TlParam[] parameters)
    {
        ConstructorId = constructorId;
        Name = name;
        IsFunction = isFunction;
        ReturnType = returnType;
        Params = parameters;

        (ReturnIsVector, ReturnIsBareVector, ReturnElementType) = TlSchemaParser.UnwrapVector(returnType);

        var byName = new Dictionary<string, TlParam>(parameters.Length, StringComparer.Ordinal);
        var groups = new Dictionary<(string Field, int Bit), List<TlParam>>();
        var hasGeneric = false;

        foreach (var p in parameters)
        {
            byName[p.Name] = p;
            if (p.IsGenericQuery)
            {
                hasGeneric = true;
            }

            if (p.IsOptional && p.FlagField != null)
            {
                var key = (p.FlagField, p.FlagBit);
                if (!groups.TryGetValue(key, out var list))
                {
                    list = new List<TlParam>(2);
                    groups[key] = list;
                }

                list.Add(p);
            }
        }

        HasGenericQuery = hasGeneric;
        ParamsByName = byName.ToFrozenDictionary(StringComparer.Ordinal);
        FlagGroups = groups
            .Select(kvp => new TlFlagGroup(
                kvp.Key.Field,
                kvp.Key.Bit,
                kvp.Value.ToArray(),
                kvp.Value.Any(p => !p.IsFlagTrue)))
            .ToArray();
    }

    public override string ToString() => $"{(IsFunction ? "func" : "type")} {Name}#{ConstructorId:x8} = {ReturnType}";
}

public sealed class TlLayerSchema
{
    private readonly IReadOnlyDictionary<uint, TlDefinition>? _historicalById;

    public int Layer { get; }
    public FrozenDictionary<uint, TlDefinition> ById { get; }
    public FrozenDictionary<string, TlDefinition> TypesByName { get; }
    public FrozenDictionary<string, TlDefinition> FunctionsByName { get; }
    public FrozenDictionary<string, TlDefinition[]> ConstructorsByReturnType { get; }

    public TlLayerSchema(
        int layer,
        IEnumerable<TlDefinition> definitions,
        IReadOnlyDictionary<uint, TlDefinition>? historicalById = null)
    {
        Layer = layer;
        _historicalById = historicalById;
        var byId = new Dictionary<uint, TlDefinition>();
        var typesByName = new Dictionary<string, TlDefinition>(StringComparer.Ordinal);
        var funcsByName = new Dictionary<string, TlDefinition>(StringComparer.Ordinal);
        var byReturn = new Dictionary<string, List<TlDefinition>>(StringComparer.Ordinal);

        foreach (var def in definitions)
        {
            byId[def.ConstructorId] = def;
            if (def.IsFunction)
            {
                funcsByName[def.Name] = def;
            }
            else
            {
                typesByName[def.Name] = def;
                if (!byReturn.TryGetValue(def.ReturnType, out var list))
                {
                    list = new List<TlDefinition>(4);
                    byReturn[def.ReturnType] = list;
                }

                list.Add(def);
            }
        }

        ById = byId.ToFrozenDictionary();
        TypesByName = typesByName.ToFrozenDictionary(StringComparer.Ordinal);
        FunctionsByName = funcsByName.ToFrozenDictionary(StringComparer.Ordinal);
        ConstructorsByReturnType = byReturn.ToFrozenDictionary(
            k => k.Key,
            v => v.Value.ToArray(),
            StringComparer.Ordinal);
    }

    public bool TryGetById(uint constructorId, [NotNullWhen(true)] out TlDefinition? def)
        => ById.TryGetValue(constructorId, out def);

    /// <summary>
    /// Looks up a constructor ID in this exact layer first, then falls back to the cross-layer
    /// historical registry (for official clients like Android DrKLO that declare e.g. Layer 237
    /// while still sending legacy method/type CIDs such as updates.getDifference#25939651 or
    /// messages.importChatInvite#6c50051c).
    /// </summary>
    public bool TryGetByIdWithHistoricalFallback(uint constructorId, [NotNullWhen(true)] out TlDefinition? def)
    {
        if (ById.TryGetValue(constructorId, out def))
        {
            return true;
        }

        if (_historicalById != null && _historicalById.TryGetValue(constructorId, out def))
        {
            return true;
        }

        def = null;
        return false;
    }

    public bool TryGetType(string name, [NotNullWhen(true)] out TlDefinition? def)
        => TypesByName.TryGetValue(name, out def);

    public bool TryGetFunction(string name, [NotNullWhen(true)] out TlDefinition? def)
        => FunctionsByName.TryGetValue(name, out def);

    public bool TryGetByName(string name, bool isFunction, [NotNullWhen(true)] out TlDefinition? def)
        => isFunction ? FunctionsByName.TryGetValue(name, out def) : TypesByName.TryGetValue(name, out def);

    public TlDefinition[] GetConstructorsForType(string boxedTypeName)
        => ConstructorsByReturnType.TryGetValue(boxedTypeName, out var arr) ? arr : [];
}
