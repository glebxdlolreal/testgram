using MyTelegram.Messenger.Services.Profile;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Help;
/// <summary>
/// Dismiss a <a href="https://corefork.telegram.org/api/config#suggestions">suggestion, see here for more info »</a>.
/// <para>
/// The dismissal is persisted per user (and per channel, for the pending suggestions carried on
/// <c>channelFull</c>), so the suggestion is not served again after the client restarts. Reads go
/// through <see cref="IDismissedSuggestionAppService"/>.
/// </para>
/// <para><c>See <a href="https://corefork.telegram.org/method/help.dismissSuggestion"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class DismissSuggestionHandler(
    IDismissedSuggestionAppService dismissedSuggestionAppService,
    IPeerHelper peerHelper,
    IObjectMessageSender objectMessageSender,
    IAccessHashHelper2? accessHashHelper = null)
    : RpcResultObjectHandler<RequestDismissSuggestion, IBool>
{
    /// <summary>Suggestion names are short config identifiers; anything longer is not one.</summary>
    private const int MaxSuggestionLength = 128;

    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestDismissSuggestion obj)
    {
        if (string.IsNullOrWhiteSpace(obj.Suggestion))
        {
            RpcErrors.RpcErrors400.InputTextEmpty.ThrowRpcError();
        }

        var suggestion = obj.Suggestion.Trim();
        if (suggestion.Length > MaxSuggestionLength)
        {
            RpcErrors.RpcErrors400.InputTextTooLong.ThrowRpcError();
        }

        // Global (app config) suggestions come with inputPeerEmpty; channel suggestions carry the
        // channel, and the access hash must be validated before persisting the dismissal.
        Peer? peer = null;
        if (obj.Peer is not null and not TInputPeerEmpty)
        {
            if (accessHashHelper != null)
            {
                await accessHashHelper.CheckAccessHashAsync(input, obj.Peer);
            }

            peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        }

        await dismissedSuggestionAppService.DismissAsync(input.UserId, peer, suggestion);

        // Per https://corefork.telegram.org/api/profile#birthday:
        // Dismissing BIRTHDAY_CONTACTS_TODAY (inverted suggestion) notifies all logged-in sessions
        // via updateConfig; dismissing BIRTHDAY_SETUP syncs the other sessions.
        if (peer == null && string.Equals(suggestion, BirthdayHelper.BirthdayContactsTodaySuggestion, StringComparison.Ordinal))
        {
            await objectMessageSender.PushMessageToPeerAsync(
                input.UserId.ToUserPeer(),
                new TUpdates
                {
                    Updates = new TVector<IUpdate>(new TUpdateConfig()),
                    Users = [],
                    Chats = [],
                    Date = CurrentDate,
                    Seq = 0
                });
        }
        else if (peer == null && string.Equals(suggestion, BirthdayHelper.BirthdaySetupSuggestion, StringComparison.Ordinal))
        {
            await objectMessageSender.PushMessageToPeerAsync(
                input.UserId.ToUserPeer(),
                new TUpdates
                {
                    Updates = new TVector<IUpdate>(new TUpdateConfig()),
                    Users = [],
                    Chats = [],
                    Date = CurrentDate,
                    Seq = 0
                },
                excludeAuthKeyId: input.PermAuthKeyId);
        }

        return new TBoolTrue();
    }
}
