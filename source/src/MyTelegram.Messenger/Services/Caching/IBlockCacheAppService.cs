namespace MyTelegram.Messenger.Services.Caching;

public interface IBlockCacheAppService
{
    Task BlockAsync(long userId,
        long targetPeerId,
        PeerType targetPeerType = PeerType.User,
        bool myStoriesFrom = false);

    Task<BlockedPeerCachePage> GetBlockedAsync(long userId,
        int offset,
        int limit,
        bool myStoriesFrom = false);

    Task<bool> IsBlockedAsync(long userId,
        long targetPeerId);

    Task<bool> IsBlockedAsync(long userId,
        long targetPeerId,
        PeerType targetPeerType) =>
        targetPeerType == PeerType.User
            ? IsBlockedAsync(userId, targetPeerId)
            : Task.FromResult(false);

    Task<bool> IsBlockedMyStoriesFromAsync(long userId,
        long targetPeerId) => Task.FromResult(false);

    async Task<(bool Blocked, bool BlockedMyStoriesFrom)> GetPeerBlockStateAsync(long userId,
        long targetPeerId,
        PeerType targetPeerType = PeerType.User)
    {
        var blocked = await IsBlockedAsync(userId, targetPeerId, targetPeerType);
        var blockedStories = targetPeerType == PeerType.User && await IsBlockedMyStoriesFromAsync(userId, targetPeerId);
        return (blocked, blockedStories);
    }

    async Task<Dictionary<long, (bool Blocked, bool BlockedMyStoriesFrom)>> GetPeerBlockStatesAsync(long userId,
        IReadOnlyCollection<long> targetUserIds)
    {
        var result = new Dictionary<long, (bool Blocked, bool BlockedMyStoriesFrom)>();
        foreach (var targetUserId in targetUserIds.Distinct())
        {
            result[targetUserId] = await GetPeerBlockStateAsync(userId, targetUserId, PeerType.User);
        }

        return result;
    }

    async Task<Dictionary<Peer, (bool Blocked, bool BlockedMyStoriesFrom)>> GetPeerBlockStatesAsync(long userId,
        IReadOnlyCollection<Peer> targetPeers)
    {
        var result = new Dictionary<Peer, (bool Blocked, bool BlockedMyStoriesFrom)>();
        foreach (var peer in targetPeers.Distinct())
        {
            result[peer] = await GetPeerBlockStateAsync(userId, peer.PeerId, peer.PeerType);
        }

        return result;
    }

    /// <summary>
    /// Returns the subset of <paramref name="ownerUserIds"/> who have blocked <paramref name="targetUserId"/>.
    /// When <paramref name="includeMyStoriesFrom"/> is true, both the main and story blocklists are checked.
    /// </summary>
    async Task<HashSet<long>> GetBlockedByUserIdsAsync(long targetUserId,
        IReadOnlyCollection<long> ownerUserIds,
        bool includeMyStoriesFrom = false)
    {
        var result = new HashSet<long>();
        foreach (var ownerId in ownerUserIds.Distinct())
        {
            if (ownerId <= 0 || ownerId == targetUserId)
            {
                continue;
            }

            if (await IsBlockedAsync(ownerId, targetUserId) ||
                (includeMyStoriesFrom && await IsBlockedMyStoriesFromAsync(ownerId, targetUserId)))
            {
                result.Add(ownerId);
            }
        }

        return result;
    }

    /// <summary>
    /// Synchronous counterpart to <see cref="GetBlockedByUserIdsAsync"/> for main-blocklist checks
    /// on synchronous user-conversion paths.
    /// </summary>
    HashSet<long> GetBlockedByUserIds(long targetUserId, IReadOnlyCollection<long> ownerUserIds) => [];

    /// <summary>
    /// Returns the subset of <paramref name="targetUserIds"/> that <paramref name="ownerUserId"/> has blocked.
    /// When <paramref name="includeMyStoriesFrom"/> is true, both the main and story blocklists are checked.
    /// </summary>
    async Task<HashSet<long>> GetBlockedUserIdsAsync(long ownerUserId,
        IReadOnlyCollection<long> targetUserIds,
        bool includeMyStoriesFrom = false)
    {
        var result = new HashSet<long>();
        foreach (var targetId in targetUserIds.Distinct())
        {
            if (targetId <= 0 || targetId == ownerUserId)
            {
                continue;
            }

            if (await IsBlockedAsync(ownerUserId, targetId) ||
                (includeMyStoriesFrom && await IsBlockedMyStoriesFromAsync(ownerUserId, targetId)))
            {
                result.Add(targetId);
            }
        }

        return result;
    }

    Task UnblockAsync(long userId,
        long targetPeerId,
        PeerType targetPeerType = PeerType.User,
        bool myStoriesFrom = false);

    Task ReplaceBlockedAsync(long userId,
        IReadOnlyCollection<Peer> peers,
        bool myStoriesFrom = false);
}

public sealed record BlockedPeerCacheItem(PeerType TargetPeerType, long TargetPeerId, int Date);

public sealed record BlockedPeerCachePage(int Count, IReadOnlyCollection<BlockedPeerCacheItem> Items);
