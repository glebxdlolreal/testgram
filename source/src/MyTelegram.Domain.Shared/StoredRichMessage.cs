namespace MyTelegram;

/// <summary>The serialized RichMessage and, for encrypted message bodies, the owner used to derive its key.</summary>
public record StoredRichMessage(byte[] Data, long? EncryptionOwnerId = null);
