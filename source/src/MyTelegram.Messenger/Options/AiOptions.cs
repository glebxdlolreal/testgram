namespace MyTelegram.Messenger.Options;

/// <summary>
/// Configuration for external AI text composition and summarization (<c>messages.composeMessageWithAI</c>
/// and <c>messages.summarizeText</c>). Bound from section <c>App:Ai</c>.
/// </summary>
public class AiOptions
{
    public const string SectionName = "App:Ai";

    /// <summary>Whether AI compose and summarize endpoints are enabled. Defaults to <c>false</c>.</summary>
    public bool Enabled { get; set; }

    /// <summary>Base URL of the AI API service (without trailing slash).</summary>
    public string BaseUrl { get; set; } = "https://sosun.xie.su";

    /// <summary>Bearer API key configured via environment/configuration. Never hardcode in source.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Per-request HTTP timeout in seconds.</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>Maximum allowed input text length in UTF-16 code units.</summary>
    public int MaxInputLength { get; set; } = 4096;

    public int MaxSummaryLength { get; set; } = 24000;
}
