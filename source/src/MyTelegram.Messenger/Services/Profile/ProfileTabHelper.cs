namespace MyTelegram.Messenger.Services.Profile;

public static class ProfileTabHelper
{
    public static string? ToTabName(IProfileTab? tab) => tab switch
    {
        TProfileTabPosts => "Posts",
        TProfileTabGifts => "Gifts",
        TProfileTabMedia => "Media",
        TProfileTabFiles => "Files",
        TProfileTabMusic => "Music",
        TProfileTabVoice => "Voice",
        TProfileTabLinks => "Links",
        TProfileTabGifs => "Gifs",
        _ => null
    };

    public static bool IsAllowedForChannel(string tabName, bool broadcast)
    {
        if (broadcast)
        {
            return true;
        }

        // Megagroups do not support the Gifts tab (TDLib ProfileTab::is_allowed_profile_tab).
        return !string.Equals(tabName, "Gifts", StringComparison.Ordinal);
    }
}
