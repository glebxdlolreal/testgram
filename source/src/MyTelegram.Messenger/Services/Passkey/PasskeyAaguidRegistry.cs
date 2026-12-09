namespace MyTelegram.Messenger.Services.Passkey;

public sealed record PasskeyProviderMetadata(string Name, long? SoftwareEmojiId = null);

/// <summary>
/// Maps WebAuthn authenticator AAGUIDs (RFC 4122 big-endian UUIDs) to human-readable passkey provider names.
/// </summary>
public static class PasskeyAaguidRegistry
{
    private static readonly Dictionary<Guid, PasskeyProviderMetadata> KnownProviders = new()
    {
        [Guid.Parse("fbfc3007-154e-4ecc-8c0b-6e020557d7bd")] = new("iCloud Keychain"),
        [Guid.Parse("dd4ec289-e01d-41c9-bb89-70fa845d4bf2")] = new("iCloud Keychain (Managed)"),
        [Guid.Parse("ea9b8d66-4d01-1d21-3ce4-b6b48cb575d4")] = new("Google Password Manager"),
        [Guid.Parse("b93fd961-f2e6-462f-b122-82002247de78")] = new("Google Password Manager"),
        [Guid.Parse("08987058-cadc-4b81-b6e1-30de50dcbe96")] = new("Windows Hello"),
        [Guid.Parse("9ddd1817-af5a-4672-a2b9-3e3dd95000a9")] = new("Windows Hello"),
        [Guid.Parse("6028b017-b1d4-4c02-b4b3-afcdafc96bb2")] = new("Windows Hello"),
        [Guid.Parse("bada5566-a7aa-401f-bd96-45619a55120d")] = new("1Password"),
        [Guid.Parse("d548826e-79b4-db40-a3d8-11116f7e8349")] = new("Bitwarden"),
        [Guid.Parse("531126d6-e717-415c-9320-3d9aa6981239")] = new("Dashlane"),
        [Guid.Parse("53414d53-554e-472d-4b45-595041535321")] = new("Samsung Pass"),
        [Guid.Parse("f3809540-7f14-49c1-a8b3-8f813b225541")] = new("KeePassXC"),
        [Guid.Parse("c5d7281e-4d58-4209-9e3c-74736c81d452")] = new("Proton Pass"),
        [Guid.Parse("2fc0579f-8113-47ea-b116-bb5a8db9202a")] = new("YubiKey 5"),
        [Guid.Parse("cb69481e-8ff7-4039-93ec-0a2729a154a8")] = new("YubiKey 5"),
        [Guid.Parse("fa2b99dc-9e39-4257-8f92-4a30d23c4118")] = new("YubiKey 5 NFC"),
        [Guid.Parse("adce0002-35bc-c60a-648b-0b25f1f05503")] = new("Chrome on Mac"),
        [Guid.Parse("de1e552d-db1d-4423-a619-566b625cdc84")] = new("Chrome on Android"),
    };

    public static PasskeyProviderMetadata Resolve(ReadOnlySpan<byte> aaguidBytes)
    {
        if (aaguidBytes.Length != 16)
        {
            return new PasskeyProviderMetadata("Passkey");
        }

        var guid = new Guid(aaguidBytes, bigEndian: true);
        if (guid == Guid.Empty)
        {
            return new PasskeyProviderMetadata("Passkey");
        }

        return KnownProviders.TryGetValue(guid, out var metadata)
            ? metadata
            : new PasskeyProviderMetadata("Passkey");
    }
}
