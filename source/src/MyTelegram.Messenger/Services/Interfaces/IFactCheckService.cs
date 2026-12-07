namespace MyTelegram.Messenger.Services.Interfaces;

/// <summary>
/// Per-account eligibility lookup for independent fact-checkers, used by
/// <c>help.getAppConfig</c> (<c>can_edit_factcheck</c>) and fact-check edit/delete handlers.
/// See https://corefork.telegram.org/api/factcheck
/// </summary>
public interface IFactCheckService
{
    Task<bool> CanEditFactCheckAsync(long userId, CancellationToken cancellationToken = default);
    Task<FactCheckEditorInfo> GetEditorInfoAsync(long userId, CancellationToken cancellationToken = default);
}
