namespace MyTelegram.Messenger.Services.Privacy;

/// <summary>
/// Evaluates global archive-retention rules configured via <c>account.setGlobalPrivacySettings</c>:
/// <c>keep_archived_unmuted</c> and <c>keep_archived_folders</c>.
/// See https://corefork.telegram.org/constructor/globalPrivacySettings
/// </summary>
public interface IGlobalPrivacyPolicy
{
    Task<bool> ShouldUnarchiveOnIncomingMessageAsync(
        long ownerUserId,
        bool isPeerMuted,
        bool isPeerInCustomFolder,
        CancellationToken cancellationToken = default);
}

public sealed class GlobalPrivacyPolicy(IPrivacyAppService privacyAppService)
    : IGlobalPrivacyPolicy, ITransientDependency
{
    public async Task<bool> ShouldUnarchiveOnIncomingMessageAsync(
        long ownerUserId,
        bool isPeerMuted,
        bool isPeerInCustomFolder,
        CancellationToken cancellationToken = default)
    {
        if (isPeerMuted)
        {
            return false;
        }

        var settings = await privacyAppService.GetGlobalPrivacySettingsAsync(ownerUserId);
        if (settings == null)
        {
            return true;
        }

        if (settings.KeepArchivedUnmuted)
        {
            return false;
        }

        if (isPeerInCustomFolder && settings.KeepArchivedFolders)
        {
            return false;
        }

        return true;
    }
}
