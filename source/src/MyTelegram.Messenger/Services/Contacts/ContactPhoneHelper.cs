using System.Text;
using MyTelegram.Messenger.Services.Hashing;

namespace MyTelegram.Messenger.Services.Contacts;

/// <summary>
/// Shared normalization and hashing helpers for the Contacts API
/// (<a href="https://corefork.telegram.org/api/contacts">Working with contacts</a>).
/// </summary>
public static class ContactPhoneHelper
{
    public const int MaxContactNameLengthCodePoints = 64;
    public const int MinNormalizedPhoneDigits = 3;
    public const int MaxNormalizedPhoneDigits = 15;
    public const int MaxContactsHashIds = 100_000;

    /// <summary>
    /// Normalizes a client-supplied phone number for contact matching by stripping common phonebook
    /// punctuation (<c>+</c>, spaces, dashes, parentheses, dots). Returns <see cref="string.Empty"/>
    /// if the input contains unexpected characters or an invalid digit count.
    /// </summary>
    public static string NormalizePhone(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var trimmed = raw.Trim();
        var sb = new StringBuilder(trimmed.Length);
        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (char.IsAsciiDigit(c))
            {
                sb.Append(c);
                continue;
            }

            if (c == '+' && sb.Length == 0)
            {
                continue;
            }

            if (c is ' ' or '-' or '(' or ')' or '.' or '\t' or '\u00A0')
            {
                continue;
            }

            return string.Empty;
        }

        if (sb.Length < MinNormalizedPhoneDigits || sb.Length > MaxNormalizedPhoneDigits)
        {
            return string.Empty;
        }

        return sb.ToString();
    }

    /// <summary>
    /// Trims a contact first/last name and truncates it to Telegram's 64 Unicode code-point limit.
    /// </summary>
    public static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var trimmed = name.Trim();
        var sb = new StringBuilder(Math.Min(trimmed.Length, MaxContactNameLengthCodePoints * 2));
        var count = 0;
        foreach (var rune in trimmed.EnumerateRunes())
        {
            if (count >= MaxContactNameLengthCodePoints)
            {
                break;
            }

            sb.Append(rune);
            count++;
        }

        return sb.ToString();
    }

    /// <summary>
    /// Computes the exact <c>contacts.getContacts</c> cache hash expected by TDLib
    /// (<c>UserManager::get_contacts_hash</c>), Telegram Android (<c>ContactsController.getContactsHash</c>)
    /// and Telegram iOS (<c>hashForCountAndIds</c>): unsigned 64-bit vector hash of
    /// <c>[saved_count, ...sorted_user_ids_up_to_100000]</c>.
    /// </summary>
    public static long ComputeContactsHash(int savedCount, IEnumerable<long> contactUserIds)
    {
        var acc = VectorHashHelper.Mix(0UL, savedCount);
        var count = 0;
        foreach (var userId in contactUserIds.Distinct().OrderBy(id => id))
        {
            if (count >= MaxContactsHashIds)
            {
                break;
            }

            acc = VectorHashHelper.Mix(acc, userId);
            count++;
        }

        return (long)acc;
    }
}
