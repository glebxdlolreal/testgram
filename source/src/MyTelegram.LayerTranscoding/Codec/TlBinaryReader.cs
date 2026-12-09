using MyTelegram.LayerTranscoding.Schema;

namespace MyTelegram.LayerTranscoding.Codec;

public sealed class TlParseException(string message, uint? unknownConstructorId = null) : Exception(message)
{
    public uint? UnknownConstructorId { get; } = unknownConstructorId;
}

public ref struct TlBinaryReader
{
    private const int MaxDepth = 64;
    private const int MaxVectorCount = 1_000_000;
    private const int MaxGzipDecompressedBytes = 32 * 1024 * 1024;

    private ReadOnlySpan<byte> _span;
    private int _pos;

    public TlBinaryReader(ReadOnlySpan<byte> data)
    {
        _span = data;
        _pos = 0;
    }

    public int Position => _pos;
    public int Remaining => _span.Length - _pos;

    public uint ReadUInt32()
    {
        EnsureAvailable(4);
        var v = BinaryPrimitives.ReadUInt32LittleEndian(_span.Slice(_pos, 4));
        _pos += 4;
        return v;
    }

    public uint PeekUInt32()
    {
        EnsureAvailable(4);
        return BinaryPrimitives.ReadUInt32LittleEndian(_span.Slice(_pos, 4));
    }

    public int ReadInt32() => unchecked((int)ReadUInt32());

    public long ReadInt64()
    {
        EnsureAvailable(8);
        var v = BinaryPrimitives.ReadInt64LittleEndian(_span.Slice(_pos, 8));
        _pos += 8;
        return v;
    }

    public double ReadDouble()
    {
        EnsureAvailable(8);
        var v = BinaryPrimitives.ReadDoubleLittleEndian(_span.Slice(_pos, 8));
        _pos += 8;
        return v;
    }

    public byte[] ReadFixedBytes(int count)
    {
        EnsureAvailable(count);
        var arr = _span.Slice(_pos, count).ToArray();
        _pos += count;
        return arr;
    }

    public byte[] ReadBytes()
    {
        EnsureAvailable(1);
        var first = _span[_pos++];
        int len;
        int headerBytes;
        if (first < 254)
        {
            len = first;
            headerBytes = 1;
        }
        else if (first == 254)
        {
            EnsureAvailable(3);
            len = _span[_pos] | (_span[_pos + 1] << 8) | (_span[_pos + 2] << 16);
            _pos += 3;
            headerBytes = 4;
        }
        else
        {
            throw new TlParseException($"Invalid TL bytes length prefix byte: 0x{first:x2}");
        }

        EnsureAvailable(len);
        var result = _span.Slice(_pos, len).ToArray();
        _pos += len;

        var pad = (4 - ((headerBytes + len) % 4)) % 4;
        if (pad > 0)
        {
            EnsureAvailable(pad);
            _pos += pad;
        }

        return result;
    }

    public string ReadString()
    {
        var bytes = ReadBytes();
        return Encoding.UTF8.GetString(bytes);
    }

    public TlValue ReadValue(TlLayerSchema schema, string typeExpr, bool isVector, bool isBareVector, int depth = 0)
    {
        if (depth > MaxDepth)
        {
            throw new TlParseException($"Maximum TL nesting depth ({MaxDepth}) exceeded.");
        }

        if (isVector)
        {
            return ReadVector(schema, typeExpr, isBareVector, depth);
        }

        return ReadNonVectorValue(schema, typeExpr, depth);
    }

    public TlValue ReadReturnValue(TlLayerSchema schema, string returnTypeExpr, int depth = 0)
    {
        // Peek for gzip_packed#3072cfa1 transparently at return value level
        if (Remaining >= 4 && PeekUInt32() == TlSchemaParser.GzipPackedConstructorId)
        {
            _ = ReadUInt32();
            var packed = ReadBytes();
            var unpacked = Gunzip(packed);
            var innerReader = new TlBinaryReader(unpacked);
            return innerReader.ReadReturnValue(schema, returnTypeExpr, depth + 1);
        }

        var (isVector, isBareVector, elemType) = TlSchemaParser.UnwrapVector(returnTypeExpr);
        return ReadValue(schema, elemType, isVector, isBareVector, depth);
    }

    public TlValue ReadBoxedObject(TlLayerSchema schema, int depth = 0)
    {
        if (depth > MaxDepth)
        {
            throw new TlParseException($"Maximum TL nesting depth ({MaxDepth}) exceeded.");
        }

        var constructorId = ReadUInt32();

        if (constructorId == TlSchemaParser.GzipPackedConstructorId)
        {
            var packed = ReadBytes();
            var unpacked = Gunzip(packed);
            var innerReader = new TlBinaryReader(unpacked);
            return innerReader.ReadBoxedObject(schema, depth + 1);
        }

        if (constructorId == TlSchemaParser.BoolTrueConstructorId)
        {
            return TlBool.True;
        }

        if (constructorId == TlSchemaParser.BoolFalseConstructorId)
        {
            return TlBool.False;
        }

        if (constructorId == TlSchemaParser.TrueConstructorId)
        {
            return new TlObject(
                schema.TryGetById(constructorId, out var trueDef)
                    ? trueDef
                    : new TlDefinition(TlSchemaParser.TrueConstructorId, "true", false, "True", []),
                new Dictionary<string, TlValue>());
        }

        if (constructorId == TlSchemaParser.NullConstructorId)
        {
            return new TlObject(
                schema.TryGetById(constructorId, out var nullDef)
                    ? nullDef
                    : new TlDefinition(TlSchemaParser.NullConstructorId, "null", false, "Null", []),
                new Dictionary<string, TlValue>());
        }

        if (constructorId == TlSchemaParser.VectorConstructorId)
        {
            // Boxed vector without statically known element type: assume boxed Object elements.
            var count = ReadInt32();
            ValidateVectorCount(count);
            var items = new List<TlValue>(count);
            for (var i = 0; i < count; i++)
            {
                items.Add(ReadBoxedObject(schema, depth + 1));
            }

            return new TlVector(items, "Object", isBare: false);
        }

        if (!schema.TryGetByIdWithHistoricalFallback(constructorId, out var def))
        {
            throw new TlParseException($"Unknown TL constructor 0x{constructorId:x8} in layer {schema.Layer}.", constructorId);
        }

        return ReadObjectBody(schema, def, depth);
    }

    public TlObject ReadObjectBody(TlLayerSchema schema, TlDefinition def, int depth = 0)
    {
        var fields = new Dictionary<string, TlValue>(def.Params.Length, StringComparer.Ordinal);
        var flagMasks = new Dictionary<string, uint>(2, StringComparer.Ordinal);
        TlValue? genericQuery = null;

        foreach (var p in def.Params)
        {
            if (p.IsFlagsMask)
            {
                var mask = ReadUInt32();
                flagMasks[p.Name] = mask;
                continue;
            }

            if (p.IsOptional && p.FlagField != null)
            {
                if (!flagMasks.TryGetValue(p.FlagField, out var mask) || ((mask & (1u << p.FlagBit)) == 0))
                {
                    continue;
                }

                if (p.IsFlagTrue)
                {
                    fields[p.Name] = TlBool.True;
                    continue;
                }
            }

            if (p.IsGenericQuery)
            {
                genericQuery = ReadBoxedObject(schema, depth + 1);
                fields[p.Name] = genericQuery;
                continue;
            }

            var val = ReadValue(schema, p.BaseType, p.IsVector, p.IsBareVector, depth + 1);
            fields[p.Name] = val;
        }

        return new TlObject(def, fields, genericQuery);
    }

    private TlVector ReadVector(TlLayerSchema schema, string elementType, bool isBareVector, int depth)
    {
        if (!isBareVector)
        {
            var cid = ReadUInt32();
            if (cid != TlSchemaParser.VectorConstructorId)
            {
                throw new TlParseException($"Expected vector#1cb5c415, got 0x{cid:x8} while reading Vector<{elementType}>.");
            }
        }

        var count = ReadInt32();
        ValidateVectorCount(count);

        var (nestedVec, nestedBare, nestedElem) = TlSchemaParser.UnwrapVector(elementType);
        var items = new List<TlValue>(count);
        for (var i = 0; i < count; i++)
        {
            items.Add(ReadValue(schema, nestedElem, nestedVec, nestedBare, depth + 1));
        }

        return new TlVector(items, elementType, isBareVector);
    }

    private TlValue ReadNonVectorValue(TlLayerSchema schema, string baseType, int depth)
    {
        switch (baseType)
        {
            case "int":
                return new TlInt(ReadInt32());
            case "long":
                return new TlLong(ReadInt64());
            case "double":
                return new TlDouble(ReadDouble());
            case "string":
                return new TlString(ReadString());
            case "bytes":
                return new TlBytes(ReadBytes());
            case "int128":
                return new TlInt128(ReadFixedBytes(16));
            case "int256":
                return new TlInt256(ReadFixedBytes(32));
            case "Bool":
            {
                var cid = ReadUInt32();
                return cid switch
                {
                    TlSchemaParser.BoolTrueConstructorId => TlBool.True,
                    TlSchemaParser.BoolFalseConstructorId => TlBool.False,
                    _ => throw new TlParseException($"Expected Bool constructor, got 0x{cid:x8}.")
                };
            }
            case "true":
                return TlBool.True;
            default:
                return ReadBoxedObject(schema, depth);
        }
    }

    private void EnsureAvailable(int count)
    {
        if (count < 0 || _pos + count > _span.Length)
        {
            throw new TlParseException($"Unexpected end of TL buffer: need {count} bytes at pos {_pos}, length {_span.Length}.");
        }
    }

    private static void ValidateVectorCount(int count)
    {
        if (count < 0 || count > MaxVectorCount)
        {
            throw new TlParseException($"Invalid TL vector length: {count}.");
        }
    }

    public static byte[] Gunzip(byte[] compressed)
    {
        using var input = new MemoryStream(compressed, writable: false);
        using var gz = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buf = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            var total = 0;
            int read;
            while ((read = gz.Read(buf, 0, buf.Length)) > 0)
            {
                total += read;
                if (total > MaxGzipDecompressedBytes)
                {
                    throw new TlParseException($"Gzip payload exceeds limit ({MaxGzipDecompressedBytes} bytes).");
                }

                output.Write(buf, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }

        return output.ToArray();
    }
}
