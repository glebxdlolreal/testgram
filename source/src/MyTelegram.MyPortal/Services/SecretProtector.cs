using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyTelegram.ApiApps;

namespace MyTelegram.MyPortal.Services;

/// <summary>
/// Encrypts sensitive push credentials (FCM service account JSON, WNS client secret) at rest in
/// MongoDB using AES-256-GCM.
/// </summary>
public sealed class SecretProtector
{
    private readonly byte[] _key;

    public SecretProtector(IOptions<PortalOptions> options, ILogger<SecretProtector> logger)
        : this(options, logger, configuration: null)
    {
    }

    [ActivatorUtilitiesConstructor]
    public SecretProtector(
        IOptions<PortalOptions> options,
        ILogger<SecretProtector> logger,
        IConfiguration? configuration)
    {
        var accessHashSecretKey = configuration?["App:AccessHashSecretKey"];
        _key = ApiAppSecretCrypto.DeriveKey(
            options.Value.EncryptionKeyBase64,
            accessHashSecretKey,
            out var usedFallback,
            out var usedEphemeral);

        if (usedFallback)
        {
            logger.LogWarning(
                "Portal:EncryptionKeyBase64 is not configured; deriving deterministic encryption key from App:AccessHashSecretKey. Configure Portal:EncryptionKeyBase64 explicitly for independent key rotation.");
        }
        else if (usedEphemeral)
        {
            logger.LogWarning(
                "Neither Portal:EncryptionKeyBase64 nor App:AccessHashSecretKey is configured; using ephemeral key (credentials will not decrypt across restarts)");
        }
    }

    public string Encrypt(string plaintext) => ApiAppSecretCrypto.Encrypt(_key, plaintext);

    public string Decrypt(string ciphertextBase64) => ApiAppSecretCrypto.Decrypt(_key, ciphertextBase64);
}
