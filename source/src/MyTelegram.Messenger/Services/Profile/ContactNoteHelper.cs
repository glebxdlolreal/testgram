using System.Buffers;
using System.Globalization;
using System.Text;

namespace MyTelegram.Messenger.Services.Profile;

/// <summary>
/// Validation, sanitization and wire serialization of private contact notes
/// (<a href="https://corefork.telegram.org/api/contacts#private-notes-for-contacts">Private notes for contacts</a>).
/// </summary>
public static class ContactNoteHelper
{
    /// <summary>Matches appConfig <c>contact_note_length_limit</c> (128 code points).</summary>
    public const int MaxLengthCodePoints = 128;

    /// <summary>
    /// Normalizes a client-supplied <see cref="ITextWithEntities"/> into storage form.
    /// Empty or whitespace-only text returns <c>(null, null)</c>, clearing the note.
    /// </summary>
    public static (string? Text, byte[]? EntitiesBytes) Normalize(ITextWithEntities? note, IAppConfigHelper? appConfigHelper = null)
    {
        if (note == null || string.IsNullOrWhiteSpace(note.Text))
        {
            return (null, null);
        }

        var maxLen = Math.Max(1, appConfigHelper?.GetInt32Value("contact_note_length_limit", MaxLengthCodePoints) ?? MaxLengthCodePoints);
        var text = TruncateCodePoints(note.Text, maxLen);
        if (string.IsNullOrWhiteSpace(text))
        {
            return (null, null);
        }

        var sanitizedEntities = SanitizeEntities(text, note.Entities);
        if (sanitizedEntities.Count == 0)
        {
            return (text, null);
        }

        return (text, SerializeEntities(sanitizedEntities));
    }

    /// <summary>
    /// Builds a TL <see cref="TTextWithEntities"/> from stored fields, or <c>null</c> when no note is set.
    /// </summary>
    public static TTextWithEntities? ToTextWithEntities(string? text, byte[]? entitiesBytes)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        return new TTextWithEntities
        {
            Text = text,
            Entities = DeserializeEntities(entitiesBytes)
        };
    }

    public static byte[]? SerializeEntities(TVector<IMessageEntity>? entities)
    {
        if (entities == null || entities.Count == 0)
        {
            return null;
        }

        var writer = new ArrayBufferWriter<byte>();
        entities.Serialize(writer);
        return writer.WrittenSpan.ToArray();
    }

    public static TVector<IMessageEntity> DeserializeEntities(byte[]? entitiesBytes)
    {
        if (entitiesBytes == null || entitiesBytes.Length == 0)
        {
            return [];
        }

        try
        {
            ReadOnlyMemory<byte> buffer = entitiesBytes;
            return buffer.Read<TVector<IMessageEntity>>() ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static string TruncateCodePoints(string text, int maxCodePoints)
    {
        var sb = new StringBuilder(Math.Min(text.Length, maxCodePoints * 2));
        var count = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (count >= maxCodePoints)
            {
                break;
            }

            sb.Append(rune);
            count++;
        }

        return sb.ToString();
    }

    /// <summary>
    /// Keeps only the formatting entities allowed by TDLib's <c>is_allowed_quote_entity_type</c>
    /// (called by <c>UserManager::set_user_note</c> via <c>remove_unallowed_quote_entities</c>) and
    /// clips any entity that extends past the truncated UTF-16 text length.
    /// </summary>
    private static TVector<IMessageEntity> SanitizeEntities(string text, TVector<IMessageEntity>? entities)
    {
        var result = new TVector<IMessageEntity>();
        if (entities == null || entities.Count == 0)
        {
            return result;
        }

        var textLength = text.Length;
        foreach (var entity in entities)
        {
            if (!IsAllowedNoteEntity(entity))
            {
                continue;
            }

            if (entity.Offset < 0 || entity.Length <= 0 || entity.Offset >= textLength)
            {
                continue;
            }

            if (entity.Offset + entity.Length > textLength)
            {
                entity.Length = textLength - entity.Offset;
            }

            if (entity.Length > 0)
            {
                result.Add(entity);
            }
        }

        return result;
    }

    private static bool IsAllowedNoteEntity(IMessageEntity entity) => entity is
        TMessageEntityBold or
        TMessageEntityItalic or
        TMessageEntityUnderline or
        TMessageEntityStrike or
        TMessageEntitySpoiler or
        TMessageEntityCustomEmoji or
        TMessageEntityFormattedDate;
}
