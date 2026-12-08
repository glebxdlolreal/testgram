using Microsoft.Extensions.Options;

namespace MyTelegram.MyPortal.Services;

public interface IPublicKeyProvider
{
    string GetPublicKeyPem();
}

public sealed class ConfiguredPublicKeyProvider(
    IOptionsMonitor<PortalOptions> options,
    ILogger<ConfiguredPublicKeyProvider> logger) : IPublicKeyProvider
{
    private string? _cachedFromFile;

    public string GetPublicKeyPem()
    {
        var cfg = options.CurrentValue;
        if (!string.IsNullOrWhiteSpace(cfg.ServerPublicKeyPem))
        {
            return cfg.ServerPublicKeyPem.Replace("\\n", "\n").Trim();
        }

        if (_cachedFromFile != null)
        {
            return _cachedFromFile;
        }

        if (!string.IsNullOrWhiteSpace(cfg.ServerPublicKeyPemPath) && File.Exists(cfg.ServerPublicKeyPemPath))
        {
            try
            {
                _cachedFromFile = File.ReadAllText(cfg.ServerPublicKeyPemPath).Trim();
                return _cachedFromFile;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to read ServerPublicKeyPemPath {Path}", cfg.ServerPublicKeyPemPath);
            }
        }

        return "-----BEGIN RSA PUBLIC KEY-----\n(Public key not configured)\n-----END RSA PUBLIC KEY-----";
    }
}
