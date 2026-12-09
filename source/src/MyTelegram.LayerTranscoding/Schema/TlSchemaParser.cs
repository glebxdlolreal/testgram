namespace MyTelegram.LayerTranscoding.Schema;

public static class TlSchemaParser
{
    public const uint VectorConstructorId = 0x1cb5c415;
    public const uint BoolFalseConstructorId = 0xbc799737;
    public const uint BoolTrueConstructorId = 0x997275b5;
    public const uint TrueConstructorId = 0x3fedd339;
    public const uint NullConstructorId = 0x56730bcc;
    public const uint GzipPackedConstructorId = 0x3072cfa1;
    public const uint MsgContainerConstructorId = 0x73f1f8dc;
    public const uint RpcResultConstructorId = 0xf35c6d01;
    public const uint RpcErrorConstructorId = 0x2144ca19;

    public static TlDefinition ParseTaggedLine(string taggedLine)
    {
        if (taggedLine.Length < 3 || taggedLine[1] != '|')
        {
            throw new FormatException($"Invalid tagged TL line: {taggedLine}");
        }

        var isFunction = taggedLine[0] == 'F';
        var line = taggedLine[2..];
        return ParseLine(line, isFunction);
    }

    public static TlDefinition ParseLine(string line, bool isFunction)
    {
        var trimmed = line.Trim().TrimEnd(';').Trim();
        var eqIdx = trimmed.LastIndexOf('=');
        if (eqIdx <= 0)
        {
            throw new FormatException($"Missing '=' in TL definition: {line}");
        }

        var left = trimmed[..eqIdx].Trim();
        var returnType = trimmed[(eqIdx + 1)..].Trim();

        var tokens = SplitTokens(left);
        if (tokens.Count == 0)
        {
            throw new FormatException($"Empty LHS in TL definition: {line}");
        }

        var head = tokens[0];
        var hashIdx = head.IndexOf('#');
        if (hashIdx <= 0)
        {
            throw new FormatException($"Missing '#constructorId' in TL definition: {line}");
        }

        var name = head[..hashIdx];
        var constructorId = Convert.ToUInt32(head[(hashIdx + 1)..], 16);

        var parameters = new List<TlParam>(Math.Max(0, tokens.Count - 1));
        for (var i = 1; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            // Skip generic type declarations like {X:Type} or {t:Type} and vector template syntax `# [ t ]`
            if ((tok.StartsWith('{') && tok.EndsWith('}')) || tok is "#" or "[" or "]" || tok.StartsWith('['))
            {
                continue;
            }

            var colonIdx = tok.IndexOf(':');
            if (colonIdx <= 0)
            {
                continue;
            }

            var paramName = tok[..colonIdx];
            var rawType = tok[(colonIdx + 1)..];
            parameters.Add(ParseParam(paramName, rawType));
        }

        return new TlDefinition(constructorId, name, isFunction, returnType, parameters.ToArray());
    }

    private static TlParam ParseParam(string name, string rawType)
    {
        var isOptional = false;
        string? flagField = null;
        var flagBit = -1;
        var typePart = rawType;

        var qIdx = rawType.IndexOf('?');
        if (qIdx > 0)
        {
            var cond = rawType[..qIdx];
            var dotIdx = cond.IndexOf('.');
            if (dotIdx > 0 && int.TryParse(cond[(dotIdx + 1)..], out var bit))
            {
                isOptional = true;
                flagField = cond[..dotIdx];
                flagBit = bit;
                typePart = rawType[(qIdx + 1)..];
            }
        }

        var isFlagsMask = typePart == "#";
        var isFlagTrue = isOptional && typePart == "true";
        var isGenericQuery = typePart is "!X" or "!t";

        var (isVector, isBareVector, baseType) = UnwrapVector(typePart);

        return new TlParam(
            Name: name,
            RawType: rawType,
            BaseType: baseType,
            IsVector: isVector,
            IsBareVector: isBareVector,
            IsOptional: isOptional,
            FlagField: flagField,
            FlagBit: flagBit,
            IsFlagTrue: isFlagTrue,
            IsFlagsMask: isFlagsMask,
            IsGenericQuery: isGenericQuery);
    }

    public static (bool IsVector, bool IsBareVector, string ElementType) UnwrapVector(string typeExpr)
    {
        if (typeExpr.StartsWith("Vector<", StringComparison.Ordinal) && typeExpr.EndsWith('>'))
        {
            return (true, false, typeExpr[7..^1]);
        }

        if (typeExpr.StartsWith("vector<", StringComparison.Ordinal) && typeExpr.EndsWith('>'))
        {
            return (true, true, typeExpr[7..^1]);
        }

        // Legacy space-separated form `Vector t`
        if (typeExpr.StartsWith("Vector ", StringComparison.Ordinal))
        {
            return (true, false, typeExpr[7..].Trim());
        }

        return (false, false, typeExpr);
    }

    private static List<string> SplitTokens(string text)
    {
        var result = new List<string>();
        var i = 0;
        var n = text.Length;
        while (i < n)
        {
            while (i < n && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            if (i >= n)
            {
                break;
            }

            var start = i;
            if (text[i] == '{')
            {
                var depth = 0;
                while (i < n)
                {
                    if (text[i] == '{') depth++;
                    else if (text[i] == '}')
                    {
                        depth--;
                        if (depth == 0) { i++; break; }
                    }
                    i++;
                }
            }
            else if (text[i] == '[')
            {
                var depth = 0;
                while (i < n)
                {
                    if (text[i] == '[') depth++;
                    else if (text[i] == ']')
                    {
                        depth--;
                        if (depth == 0) { i++; break; }
                    }
                    i++;
                }
            }
            else
            {
                var angleDepth = 0;
                while (i < n && (!char.IsWhiteSpace(text[i]) || angleDepth > 0))
                {
                    if (text[i] == '<') angleDepth++;
                    else if (text[i] == '>' && angleDepth > 0) angleDepth--;
                    i++;
                }
            }

            result.Add(text[start..i]);
        }

        return result;
    }
}
