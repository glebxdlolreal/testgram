namespace MyTelegram.Messenger.Services.Privacy;

/// <summary>
/// Shared masking applied when a viewer is not allowed to see a privacy-protected field.
/// See https://corefork.telegram.org/api/privacy and https://corefork.telegram.org/api/profile#online-status
/// </summary>
public static class PrivacyMaskingHelper
{
    private const int ThreeDaysSeconds = 3 * 24 * 60 * 60;
    private const int SevenDaysSeconds = 7 * 24 * 60 * 60;
    private const int ThirtyDaysSeconds = 30 * 24 * 60 * 60;

    /// <summary>
    /// Coarsens an exact last seen timestamp into <c>userStatusRecently</c>, <c>userStatusLastWeek</c>,
    /// <c>userStatusLastMonth</c> or <c>userStatusEmpty</c>. When <paramref name="byMe"/> is true,
    /// indicates that the viewer can't see the exact timestamp because the viewer hid their own
    /// status from this user (reciprocity rule).
    /// </summary>
    public static IUserStatus MaskStatusTimestamp(IUserStatus? status, bool byMe = false, int? nowUnix = null)
    {
        var now = nowUnix ?? DateTime.UtcNow.ToTimestamp();
        return status switch
        {
            TUserStatusOnline => new TUserStatusRecently { ByMe = byMe },
            TUserStatusOffline offline => CoarsenOffline(offline.WasOnline, now, byMe),
            TUserStatusRecently recently => new TUserStatusRecently { ByMe = recently.ByMe || byMe },
            TUserStatusLastWeek lastWeek => new TUserStatusLastWeek { ByMe = lastWeek.ByMe || byMe },
            TUserStatusLastMonth lastMonth => new TUserStatusLastMonth { ByMe = lastMonth.ByMe || byMe },
            TUserStatusEmpty empty => empty,
            _ => new TUserStatusRecently { ByMe = byMe }
        };
    }

    private static IUserStatus CoarsenOffline(int wasOnline, int nowUnix, bool byMe)
    {
        var age = Math.Max(0, nowUnix - wasOnline);
        if (age < ThreeDaysSeconds)
        {
            return new TUserStatusRecently { ByMe = byMe };
        }

        if (age < SevenDaysSeconds)
        {
            return new TUserStatusLastWeek { ByMe = byMe };
        }

        if (age < ThirtyDaysSeconds)
        {
            return new TUserStatusLastMonth { ByMe = byMe };
        }

        return new TUserStatusEmpty();
    }

    /// <inheritdoc cref="MaskStatusTimestamp"/>
    public static void HideStatusTimestamp(IUser user, bool byMe = false)
    {
        if (user is TUser tUser)
        {
            tUser.Status = MaskStatusTimestamp(tUser.Status, byMe);
        }
    }
}
