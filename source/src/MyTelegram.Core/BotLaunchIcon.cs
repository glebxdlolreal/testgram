using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MyTelegram.Core;

/// <summary>Telegram vector thumbnails omit the first M and final z. See corefork.telegram.org/api/files#vector-thumbnails.</summary>
public static partial class BotLaunchIcon
{
    private const string Alphabet = "AACAAAAHAAALMAAAQASTAVAAAZaacaaaahaaalmaaaqastava.az0123456789-,";
    private const int MaxLength = 16384;

    [GeneratedRegex(@"\G\s*(?:([MmLlHhVvCcSsQqTtAaZz])|(?:(,)\s*)?([-+]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[Ee][-+]?[0-9]+)?))")]
    private static partial Regex Part();

    public static string? Normalize(string? input)
    {
        if (input == null || input.Length > 102400) return null;
        var path = input.Trim();
        if (path.Length < 4 || path[0] != 'M') return null;
        var output = new StringBuilder();
        var position = 0;
        var command = ' ';
        var arity = 0;
        var count = 0;
        var drawn = false;
        foreach (Match match in Part().Matches(path))
        {
            position += match.Length;
            if (match.Groups[1].Success)
            {
                if (arity > 0 && (count == 0 || count % arity != 0)) return null;
                command = char.ToUpperInvariant(match.Groups[1].Value[0]);
                arity = command switch { 'Z' => 0, 'H' or 'V' => 1, 'C' => 6, 'Q' or 'S' => 4, 'A' => 7, _ => 2 };
                count = 0;
                output.Append(match.Groups[1].Value);
            }
            else
            {
                if (arity == 0 || count == 0 && match.Groups[2].Length != 0 ||
                    !double.TryParse(match.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                    Math.Abs(value) > 8192) return null;
                if (command == 'A' && (count % 7 is 3 or 4 && value is not (0 or 1) || count % 7 < 2 && value < 0)) return null;
                if (command != 'M' || count >= 2) drawn = true;
                if (count++ != 0) output.Append(',');
                output.Append(value.ToString("0.######", CultureInfo.InvariantCulture));
            }
            if (output.Length > MaxLength) return null;
        }
        if (!drawn || position != path.Length || arity != 0 && (count == 0 || count % arity != 0)) return null;
        if (command == 'Z') output.Length--;
        return output.Append('z').ToString();
    }

    public static byte[]? Encode(string path)
    {
        if (Normalize(path) is not { } normalized) return null;
        var bytes = new List<byte>(normalized.Length);
        for (var i = 1; i < normalized.Length - 1; i++)
        {
            var c = normalized[i];
            // The low three ranges encode 0..63 with no prefix, a minus, or a comma.
            if (c is ',' or '-' && char.IsAsciiDigit(normalized[i + 1]))
            {
                var value = normalized[++i] - '0';
                if (value is >= 1 and <= 6 && char.IsAsciiDigit(normalized[i + 1]) && value * 10 + normalized[i + 1] - '0' <= 63)
                    value = value * 10 + normalized[++i] - '0';
                bytes.Add((byte)((c == ',' ? 128 : 64) + value));
            }
            else bytes.Add((byte)(192 + Alphabet.IndexOf(c)));
        }
        return bytes.ToArray();
    }

    public static string? Decode(byte[]? bytes)
    {
        if (bytes is not { Length: > 0 and <= MaxLength }) return null;
        var path = new StringBuilder("M");
        foreach (var b in bytes)
        {
            if (b >= 192) path.Append(Alphabet[b - 192]);
            else
            {
                if (b >= 128) path.Append(',');
                else if (b >= 64) path.Append('-');
                path.Append((b & 63).ToString(CultureInfo.InvariantCulture));
            }
        }
        return Normalize(path.Append('z').ToString());
    }
}
