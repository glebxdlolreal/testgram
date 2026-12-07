namespace MyTelegram.Messenger.Services.Profile;

/// <summary>
/// Calendar validation and ±1-day matching for user birthdays
/// (<a href="https://corefork.telegram.org/api/profile#birthday">api/profile#birthday</a>).
/// </summary>
public static class BirthdayHelper
{
    public const string BirthdaySetupSuggestion = "BIRTHDAY_SETUP";
    public const string BirthdayContactsTodaySuggestion = "BIRTHDAY_CONTACTS_TODAY";

    /// <summary>
    /// Validates a real calendar date; without a year Feb 29 is allowed. With a year the age must
    /// satisfy <c>0 &lt;= years &lt;= 150</c> (with +1 day tolerance for UTC timezone offsets).
    /// </summary>
    public static bool IsValid(int day, int month, int? year, DateTime? utcNow = null)
    {
        if (month is < 1 or > 12 || day < 1)
        {
            return false;
        }

        if (year == null)
        {
            return day <= DateTime.DaysInMonth(2000, month);
        }

        var today = (utcNow ?? DateTime.UtcNow).Date;
        if (year.Value < today.Year - 150 || year.Value > today.Year || day > DateTime.DaysInMonth(year.Value, month))
        {
            return false;
        }

        var birthDate = new DateTime(year.Value, month, day);
        if (birthDate > today.AddDays(1))
        {
            return false;
        }

        // Exact age in completed years must be <= 150.
        var age = today.Year - birthDate.Year;
        if (birthDate > today.AddYears(-age))
        {
            age--;
        }

        return age is >= 0 and <= 150;
    }

    /// <summary>
    /// Returns true if <paramref name="day"/>/<paramref name="month"/> falls within -1 / 0 / +1 days
    /// of <paramref name="utcNow"/> (handling year wraparound Dec 31 ↔ Jan 1 and Feb 29 in non-leap years).
    /// </summary>
    public static bool IsWithinOneDay(int day, int month, DateTime? utcNow = null)
    {
        if (month is < 1 or > 12 || day is < 1 or > 31)
        {
            return false;
        }

        var today = (utcNow ?? DateTime.UtcNow).Date;
        var yesterday = today.AddDays(-1);
        var tomorrow = today.AddDays(1);

        if (MatchesDate(day, month, yesterday) ||
            MatchesDate(day, month, today) ||
            MatchesDate(day, month, tomorrow))
        {
            return true;
        }

        // In non-leap years, Feb 29 birthdays are observed adjacent to Feb 28 / Mar 1.
        if (month == 2 && day == 29 && !DateTime.IsLeapYear(today.Year))
        {
            return (today.Month == 2 && today.Day == 28) || (today.Month == 3 && today.Day == 1);
        }

        return false;
    }

    private static bool MatchesDate(int day, int month, DateTime date) =>
        date.Day == day && date.Month == month;
}
