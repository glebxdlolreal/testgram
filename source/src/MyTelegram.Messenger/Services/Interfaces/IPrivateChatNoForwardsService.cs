namespace MyTelegram.Messenger.Services.Interfaces;

public readonly record struct PrivateChatNoForwardsState(bool Enabled, long EnabledByUserId);

public interface IPrivateChatNoForwardsService
{
    Task<PrivateChatNoForwardsState> GetStateAsync(long userIdA, long userIdB, CancellationToken cancellationToken = default);
    Task<bool> IsProtectedAsync(long userIdA, long userIdB, CancellationToken cancellationToken = default);
    Task SetEnabledAsync(long actorUserId, long peerUserId, bool enabled, int now, CancellationToken cancellationToken = default);
    Task<bool> TryClaimRequestAsync(long ownerUserId, int requestMsgId, int now, CancellationToken cancellationToken = default);
}
