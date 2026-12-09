namespace MyTelegram.GatewayServer.Configurations;

public class MyTelegramGatewayServerOption
{
    public int ThisDcId { get; set; }
    public bool MediaOnly { get; set; }
    public List<GatewayServerItem> Servers { get; set; } = new();
    public bool UseForwardedHeaders { get; set; }

    /// <summary>
    /// Optional MTProxy secret (32-hex raw, <c>dd</c>+32-hex padded, or <c>ee</c>+32-hex+domain FakeTLS).
    /// Also configurable via <see cref="MtProxy"/> (<c>App__MtProxy__Secret</c>).
    /// </summary>
    public string? MtProxySecret { get; set; }

    public MtProxyConfig MtProxy { get; set; } = new();

    /// <summary>Default max wait duration (ms) for HTTP MTProto / <c>http_wait</c> requests.</summary>
    public int HttpWaitTimeoutMs { get; set; } = 25_000;

    public string? DatabaseName { get; set; }
    public string? ReadModelDatabaseName { get; set; }
    public int TempAuthKeyExpirationMinutes { get; set; } = 1500;
    public LayerTranscodingConfig LayerTranscoding { get; set; } = new();

    public string? ResolveMtProxySecret() =>
        !string.IsNullOrWhiteSpace(MtProxy?.Secret) ? MtProxy.Secret : MtProxySecret;
}

public class LayerTranscodingConfig
{
    public bool Enabled { get; set; } = true;
}

public class MtProxyConfig
{
    public bool Enabled { get; set; } = true;
    public string? Secret { get; set; }
    public int MaxClockSkewSeconds { get; set; } = 300;
}
