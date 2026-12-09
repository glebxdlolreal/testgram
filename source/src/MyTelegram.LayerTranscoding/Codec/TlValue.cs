using MyTelegram.LayerTranscoding.Schema;

namespace MyTelegram.LayerTranscoding.Codec;

public abstract class TlValue;

public sealed class TlInt(int value) : TlValue
{
    public int Value { get; } = value;
    public override string ToString() => Value.ToString();
}

public sealed class TlLong(long value) : TlValue
{
    public long Value { get; } = value;
    public override string ToString() => Value.ToString();
}

public sealed class TlDouble(double value) : TlValue
{
    public double Value { get; } = value;
    public override string ToString() => Value.ToString("G17");
}

public sealed class TlString(string value) : TlValue
{
    public string Value { get; } = value;
    public override string ToString() => $"\"{Value}\"";
}

public sealed class TlBytes(byte[] value) : TlValue
{
    public byte[] Value { get; } = value;
    public override string ToString() => $"bytes[{Value.Length}]";
}

public sealed class TlInt128(byte[] value) : TlValue
{
    public byte[] Value { get; } = value.Length == 16
        ? value
        : throw new ArgumentException($"int128 requires 16 bytes, got {value.Length}.");
}

public sealed class TlInt256(byte[] value) : TlValue
{
    public byte[] Value { get; } = value.Length == 32
        ? value
        : throw new ArgumentException($"int256 requires 32 bytes, got {value.Length}.");
}

public sealed class TlBool(bool value) : TlValue
{
    public static readonly TlBool True = new(true);
    public static readonly TlBool False = new(false);

    public bool Value { get; } = value;
    public static TlBool From(bool v) => v ? True : False;
    public override string ToString() => Value ? "true" : "false";
}

public sealed class TlVector(List<TlValue> items, string elementType, bool isBare = false) : TlValue
{
    public List<TlValue> Items { get; } = items;
    public string ElementType { get; } = elementType;
    public bool IsBare { get; } = isBare;
    public override string ToString() => $"Vector<{ElementType}>[{Items.Count}]";
}

public sealed class TlObject(
    TlDefinition definition,
    Dictionary<string, TlValue> fields,
    TlValue? genericQuery = null) : TlValue
{
    public TlDefinition Definition { get; } = definition;
    public Dictionary<string, TlValue> Fields { get; } = fields;
    public TlValue? GenericQuery { get; set; } = genericQuery;

    public bool TryGetField(string name, [NotNullWhen(true)] out TlValue? value)
        => Fields.TryGetValue(name, out value);

    public override string ToString() => $"{Definition.Name}#{Definition.ConstructorId:x8}";
}

public sealed class TlRaw(byte[] bytes) : TlValue
{
    public byte[] Bytes { get; } = bytes;
    public override string ToString() => $"raw[{Bytes.Length}]";
}
