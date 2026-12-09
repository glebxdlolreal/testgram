using MyTelegram.LayerTranscoding.Schema;

namespace MyTelegram.LayerTranscoding.Codec;

public sealed class TlBinaryWriter
{
    private readonly ArrayBufferWriter<byte> _buffer;

    public TlBinaryWriter(int initialCapacity = 256)
    {
        _buffer = new ArrayBufferWriter<byte>(initialCapacity);
    }

    public ReadOnlyMemory<byte> WrittenMemory => _buffer.WrittenMemory;
    public ReadOnlySpan<byte> WrittenSpan => _buffer.WrittenSpan;
    public int WrittenCount => _buffer.WrittenCount;
    public byte[] ToArray() => _buffer.WrittenSpan.ToArray();

    public void WriteUInt32(uint value)
    {
        var span = _buffer.GetSpan(4);
        BinaryPrimitives.WriteUInt32LittleEndian(span, value);
        _buffer.Advance(4);
    }

    public void WriteInt32(int value) => WriteUInt32(unchecked((uint)value));

    public void WriteInt64(long value)
    {
        var span = _buffer.GetSpan(8);
        BinaryPrimitives.WriteInt64LittleEndian(span, value);
        _buffer.Advance(8);
    }

    public void WriteDouble(double value)
    {
        var span = _buffer.GetSpan(8);
        BinaryPrimitives.WriteDoubleLittleEndian(span, value);
        _buffer.Advance(8);
    }

    public void WriteRawBytes(ReadOnlySpan<byte> raw)
    {
        var span = _buffer.GetSpan(raw.Length);
        raw.CopyTo(span);
        _buffer.Advance(raw.Length);
    }

    public void WriteBytes(ReadOnlySpan<byte> data)
    {
        var len = data.Length;
        int headerBytes;
        if (len < 254)
        {
            var h = _buffer.GetSpan(1);
            h[0] = (byte)len;
            _buffer.Advance(1);
            headerBytes = 1;
        }
        else
        {
            var h = _buffer.GetSpan(4);
            h[0] = 254;
            h[1] = (byte)(len & 0xFF);
            h[2] = (byte)((len >> 8) & 0xFF);
            h[3] = (byte)((len >> 16) & 0xFF);
            _buffer.Advance(4);
            headerBytes = 4;
        }

        if (len > 0)
        {
            var dst = _buffer.GetSpan(len);
            data.CopyTo(dst);
            _buffer.Advance(len);
        }

        var pad = (4 - ((headerBytes + len) % 4)) % 4;
        if (pad > 0)
        {
            var p = _buffer.GetSpan(pad);
            p[..pad].Clear();
            _buffer.Advance(pad);
        }
    }

    public void WriteString(string value)
    {
        var byteCount = Encoding.UTF8.GetByteCount(value);
        if (byteCount == 0)
        {
            WriteBytes(ReadOnlySpan<byte>.Empty);
            return;
        }

        var rented = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            var written = Encoding.UTF8.GetBytes(value, rented);
            WriteBytes(rented.AsSpan(0, written));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public void WriteValue(TlValue value)
    {
        switch (value)
        {
            case TlInt i:
                WriteInt32(i.Value);
                break;
            case TlLong l:
                WriteInt64(l.Value);
                break;
            case TlDouble d:
                WriteDouble(d.Value);
                break;
            case TlString s:
                WriteString(s.Value);
                break;
            case TlBytes b:
                WriteBytes(b.Value);
                break;
            case TlInt128 i128:
                WriteRawBytes(i128.Value);
                break;
            case TlInt256 i256:
                WriteRawBytes(i256.Value);
                break;
            case TlBool bo:
                WriteUInt32(bo.Value ? TlSchemaParser.BoolTrueConstructorId : TlSchemaParser.BoolFalseConstructorId);
                break;
            case TlVector vec:
                WriteVector(vec);
                break;
            case TlObject obj:
                WriteObject(obj);
                break;
            case TlRaw raw:
                WriteRawBytes(raw.Bytes);
                break;
            default:
                throw new InvalidOperationException($"Unsupported TlValue type: {value.GetType().Name}");
        }
    }

    public void WriteVector(TlVector vec)
    {
        if (!vec.IsBare)
        {
            WriteUInt32(TlSchemaParser.VectorConstructorId);
        }

        WriteInt32(vec.Items.Count);
        foreach (var item in vec.Items)
        {
            WriteValue(item);
        }
    }

    public void WriteObject(TlObject obj)
    {
        var def = obj.Definition;
        WriteUInt32(def.ConstructorId);

        // Compute every # flag mask cleanly, respecting shared flag bits (all non-true siblings must be present).
        var masks = ComputeFlagMasks(obj);

        foreach (var p in def.Params)
        {
            if (p.IsFlagsMask)
            {
                WriteUInt32(masks.GetValueOrDefault(p.Name));
                continue;
            }

            if (p.IsOptional && p.FlagField != null)
            {
                if (!masks.TryGetValue(p.FlagField, out var mask) || ((mask & (1u << p.FlagBit)) == 0))
                {
                    continue;
                }

                if (p.IsFlagTrue)
                {
                    // Flag-only boolean occupies zero wire bytes.
                    continue;
                }
            }

            if (p.IsGenericQuery)
            {
                var q = obj.GenericQuery ?? (obj.Fields.TryGetValue(p.Name, out var qf) ? qf : null)
                    ?? throw new InvalidOperationException($"Missing generic query '{p.Name}' on {def.Name}.");
                WriteValue(q);
                continue;
            }

            if (!obj.Fields.TryGetValue(p.Name, out var fieldVal))
            {
                throw new InvalidOperationException($"Missing required TL field '{p.Name}' ({p.RawType}) on {def.Name}#{def.ConstructorId:x8}.");
            }

            WriteValue(fieldVal);
        }
    }

    public static Dictionary<string, uint> ComputeFlagMasks(TlObject obj)
    {
        var masks = new Dictionary<string, uint>(2, StringComparer.Ordinal);
        var def = obj.Definition;
        if (def.FlagGroups.Length == 0)
        {
            return masks;
        }

        foreach (var group in def.FlagGroups)
        {
            bool setBit;
            if (!group.HasNonTrueParam)
            {
                // Pure boolean flag(s): set if any param in the group is present and true.
                setBit = false;
                foreach (var p in group.Params)
                {
                    if (obj.Fields.TryGetValue(p.Name, out var v) && v is TlBool { Value: true })
                    {
                        setBit = true;
                        break;
                    }
                }
            }
            else
            {
                // One or more value params (possibly sharing the bit with a `true` flag):
                // bit may be set ONLY if EVERY non-true param in the group is present.
                setBit = true;
                foreach (var p in group.Params)
                {
                    if (p.IsFlagTrue)
                    {
                        continue;
                    }

                    if (!obj.Fields.ContainsKey(p.Name))
                    {
                        setBit = false;
                        break;
                    }
                }
            }

            if (setBit)
            {
                masks[group.FlagField] = masks.GetValueOrDefault(group.FlagField) | (1u << group.FlagBit);
            }
        }

        return masks;
    }

    public static byte[] Gzip(ReadOnlySpan<byte> plain)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            gz.Write(plain);
        }

        return ms.ToArray();
    }

    public static byte[] WrapGzipPacked(ReadOnlySpan<byte> plain)
    {
        var compressed = Gzip(plain);
        var writer = new TlBinaryWriter(compressed.Length + 16);
        writer.WriteUInt32(TlSchemaParser.GzipPackedConstructorId);
        writer.WriteBytes(compressed);
        return writer.ToArray();
    }
}
