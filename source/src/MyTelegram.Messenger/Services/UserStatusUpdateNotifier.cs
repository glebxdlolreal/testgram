using MyTelegram.Messenger.Services.Caching;
using MyTelegram.Messenger.Services.Privacy;

namespace MyTelegram.Messenger.Services;

/// <summary>
/// Pushes <c>updateUserStatus</c> after a user goes online or offline.
/// <para>
/// <c>user.status</c> is part of the
/// <a href="https://corefork.telegram.org/api/peers#peer-info-database">peer info database</a> and is
/// meant to be kept fresh reactively; without this update a contact list shows whoever was online
/// when it was last fetched.
/// </para>
/// </summary>
public interface IUserStatusUpdateNotifier
{
    /// <summary>
    /// Delivers the current status to the user's other sessions and to everyone who has them as a
    /// contact, masking the exact timestamp for viewers disallowed by <c>privacyKeyStatusTimestamp</c>
    /// or reciprocity (<c>by_me</c>).
    /// </summary>
    Task NotifyStatusChangedAsync(IRequestInput input, long userId);
}

public sealed class UserStatusUpdateNotifier(
    IUserStatusCacheAppService userStatusCacheAppService,
    IPrivacyAppService privacyAppService,
    IUserAppService userAppService,
    IQueryProcessor queryProcessor,
    IObjectMessageSender objectMessageSender,
    IBlockCacheAppService blockCacheAppService)
    : IUserStatusUpdateNotifier, ITransientDependency
{
    public async Task NotifyStatusChangedAsync(IRequestInput input, long userId)
    {
        var status = userStatusCacheAppService.GetUserStatus(userId);

        var excludeKeyId = input.PermAuthKeyId != 0 ? input.PermAuthKeyId : input.AuthKeyId;
        await objectMessageSender.PushMessageToPeerAsync(new Peer(PeerType.User, userId), StatusUpdates(userId, status),
            excludeAuthKeyId: excludeKeyId);

        var viewerIds = await queryProcessor.ProcessAsync(
            new GetContactSelfUserIdListByTargetUserIdQuery(userId));

        var distinctViewerIds = viewerIds.Where(p => p != userId).Distinct().ToList();
        if (distinctViewerIds.Count == 0)
        {
            return;
        }

        var blockedViewerIds = await blockCacheAppService.GetBlockedUserIdsAsync(userId, distinctViewerIds) ?? [];
        var viewerUsers = (await userAppService.GetListAsync(distinctViewerIds) ?? [])
            .ToDictionary(u => u.UserId);
        var maskedByTarget = PrivacyMaskingHelper.MaskStatusTimestamp(status, byMe: false);
        var maskedByViewer = PrivacyMaskingHelper.MaskStatusTimestamp(status, byMe: true);

        foreach (var viewerId in distinctViewerIds)
        {
            // Blocked peers must never receive online/offline status pushes from the blocker.
            if (blockedViewerIds.Contains(viewerId))
            {
                continue;
            }

            var hiddenByTarget = false;
            await privacyAppService.ApplyPrivacyAsync(viewerId, userId, _ => hiddenByTarget = true,
                PrivacyType.StatusTimestamp);

            IUserStatus visibleStatus;
            if (hiddenByTarget)
            {
                visibleStatus = maskedByTarget;
            }
            else
            {
                // Reciprocity: non-Premium viewers who hide their own last seen from this user see
                // a coarse status with by_me=true.
                var viewerIsPremium = viewerUsers.TryGetValue(viewerId, out var viewerUser) && viewerUser.Premium;
                var hiddenByViewer = false;
                if (!viewerIsPremium)
                {
                    await privacyAppService.ApplyPrivacyAsync(userId, viewerId, _ => hiddenByViewer = true,
                        PrivacyType.StatusTimestamp);
                }

                visibleStatus = hiddenByViewer ? maskedByViewer : status;
            }

            await objectMessageSender.PushMessageToPeerAsync(new Peer(PeerType.User, viewerId),
                StatusUpdates(userId, visibleStatus));
        }
    }

    private static TUpdates StatusUpdates(long userId, IUserStatus status)
    {
        return new TUpdates
        {
            Updates = new TVector<IUpdate>(new TUpdateUserStatus { UserId = userId, Status = status }),
            Users = new TVector<IUser>(),
            Chats = new TVector<IChat>(),
            Date = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
    }
}
