using System.Text.RegularExpressions;

namespace MyTelegram.Queries;

public enum MessageSearchMode { Text, Mentions, Replies, Quotes, ExactWord, History }

public readonly record struct MessageSearch(MessageSearchMode Mode, string Text)
{
    private const string WordChar = @"[\p{L}\p{M}\p{N}\p{Pc}]";

    public static MessageSearch Parse(string? query, bool hasChat)
    {
        var q = query?.Trim() ?? string.Empty;
        return q switch
        {
            "@" => new(MessageSearchMode.Mentions, ""),
            "#m" => new(MessageSearchMode.Replies, ""),
            "+" or "-" when hasChat => new(MessageSearchMode.History, ""),
            _ when q.Equals("quote", StringComparison.OrdinalIgnoreCase) ||
                   q.Equals("quotes", StringComparison.OrdinalIgnoreCase) => new(MessageSearchMode.Quotes, "\""),
            _ when q.Length > 2 && q[0] == '"' && q[^1] == '"' &&
                   Regex.IsMatch(q[1..^1], $@"\A{WordChar}+\z") => new(MessageSearchMode.ExactWord, q[1..^1]),
            _ => new(MessageSearchMode.Text, q)
        };
    }

    public Regex? TextPattern() => Mode switch
    {
        MessageSearchMode.ExactWord => new($"(?<!{WordChar}){Regex.Escape(Text)}(?!{WordChar})",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        MessageSearchMode.Quotes => new("\""),
        _ => null
    };
}
