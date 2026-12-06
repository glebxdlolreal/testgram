using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.StarGifts;

/// <summary>
/// The profile a gift list or a gift action refers to.
/// </summary>
/// <param name="UserId">Owning user (0 for a channel).</param>
/// <param name="ChannelId">Owning channel (0 for a user).</param>
/// <param name="CanManage">The caller may change this profile's gifts: it is the caller, or a channel
/// the caller administers with <c>post_messages</c>.</param>
public sealed record StarGiftOwner(long UserId, long ChannelId, bool CanManage)
{
    public bool IsChannel => ChannelId > 0;

    public FilterDefinition<SavedStarGiftDocument> SavedFilter => IsChannel
        ? Builders<SavedStarGiftDocument>.Filter.Eq(d => d.OwnerChannelId, ChannelId)
        : Builders<SavedStarGiftDocument>.Filter.Eq(d => d.OwnerUserId, UserId) &
          Builders<SavedStarGiftDocument>.Filter.Eq(d => d.OwnerChannelId, 0L);

    public FilterDefinition<StarGiftCollectionDocument> CollectionFilter => IsChannel
        ? Builders<StarGiftCollectionDocument>.Filter.Eq(d => d.OwnerChannelId, ChannelId)
        : Builders<StarGiftCollectionDocument>.Filter.Eq(d => d.OwnerUserId, UserId) &
          Builders<StarGiftCollectionDocument>.Filter.Eq(d => d.OwnerChannelId, 0L);

    public IPeer ToPeer() => IsChannel ? new TPeerChannel { ChannelId = ChannelId } : new TPeerUser { UserId = UserId };
}

public interface IStarGiftAccessService
{
    /// <summary>Resolves the profile an <c>InputPeer</c> names and whether the caller may manage it.</summary>
    Task<StarGiftOwner> ResolveOwnerAsync(IRequestInput input, IInputPeer peer);

    /// <summary>
    /// Resolves an <c>InputSavedStarGift</c> to the stored gift, enforcing that the caller may manage
    /// it. Throws the documented error when the reference is empty, unknown or not the caller's.
    /// </summary>
    Task<(SavedStarGiftDocument Gift, StarGiftOwner Owner)> ResolveSavedAsync(IRequestInput input, IInputSavedStarGift inputGift);

    /// <summary>Like <see cref="ResolveSavedAsync"/> but returns null instead of throwing for unknown gifts.</summary>
    Task<(SavedStarGiftDocument Gift, StarGiftOwner Owner)?> TryResolveSavedAsync(IRequestInput input, IInputSavedStarGift inputGift);

    /// <summary>Whether <paramref name="userId"/> may manage gifts of <paramref name="channelId"/>.</summary>
    Task<bool> CanManageChannelAsync(long userId, long channelId);
}

/// <inheritdoc cref="IStarGiftAccessService"/>
public sealed class StarGiftAccessService(IMongoDatabase mongoDatabase, IQueryProcessor queryProcessor)
    : IStarGiftAccessService, ITransientDependency
{
    private IMongoCollection<SavedStarGiftDocument> Saved => mongoDatabase.GetCollection<SavedStarGiftDocument>("saved-star-gifts");

    public async Task<StarGiftOwner> ResolveOwnerAsync(IRequestInput input, IInputPeer peer)
    {
        switch (peer)
        {
            case TInputPeerSelf:
                return new StarGiftOwner(input.UserId, 0, true);
            case TInputPeerUser u:
                return new StarGiftOwner(u.UserId, 0, u.UserId == input.UserId);
            case TInputPeerChannel ch:
            {
                var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(ch.ChannelId));
                if (channel == null)
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                return new StarGiftOwner(0, ch.ChannelId, IsAdmin(channel!, input.UserId));
            }
            default:
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                return null!;
        }
    }

    public async Task<bool> CanManageChannelAsync(long userId, long channelId)
    {
        var channel = await queryProcessor.ProcessAsync(new GetChannelByIdQuery(channelId));
        return channel != null && IsAdmin(channel, userId);
    }

    public async Task<(SavedStarGiftDocument Gift, StarGiftOwner Owner)> ResolveSavedAsync(IRequestInput input, IInputSavedStarGift inputGift)
    {
        var resolved = await TryResolveSavedAsync(input, inputGift);
        if (resolved == null)
        {
            StarGiftErrors.NotFound();
        }

        return resolved!.Value;
    }

    public async Task<(SavedStarGiftDocument Gift, StarGiftOwner Owner)?> TryResolveSavedAsync(IRequestInput input, IInputSavedStarGift inputGift)
    {
        switch (inputGift)
        {
            case TInputSavedStarGiftUser u:
            {
                if (u.MsgId <= 0)
                {
                    StarGiftErrors.MessageIdInvalid();
                }

                var owner = new StarGiftOwner(input.UserId, 0, true);
                var doc = await Saved.Find(owner.SavedFilter & SavedStarGiftMsgIdHelper.MatchMsgId(u.MsgId))
                    .SortByDescending(d => d.Date).FirstOrDefaultAsync();
                return doc == null ? null : (doc, owner);
            }
            case TInputSavedStarGiftChat c:
            {
                if (c.SavedId == 0)
                {
                    StarGiftErrors.SavedIdEmpty();
                }

                if (c.Peer is not TInputPeerChannel ch)
                {
                    if (c.Peer is TInputPeerSelf || (c.Peer is TInputPeerUser pu && pu.UserId == input.UserId))
                    {
                        var self = new StarGiftOwner(input.UserId, 0, true);
                        var own = await Saved.Find(self.SavedFilter & Builders<SavedStarGiftDocument>.Filter.Eq(d => d.RandomId, c.SavedId)).FirstOrDefaultAsync();
                        return own == null ? null : (own, self);
                    }

                    StarGiftErrors.PeerInvalid();
                    return null;
                }

                var owner = await ResolveOwnerAsync(input, ch);
                if (!owner.CanManage)
                {
                    RpcErrors.RpcErrors403.ChatAdminRequired.ThrowRpcError();
                }

                var doc = await Saved.Find(owner.SavedFilter & Builders<SavedStarGiftDocument>.Filter.Eq(d => d.RandomId, c.SavedId))
                    .FirstOrDefaultAsync();
                return doc == null ? null : (doc, owner);
            }
            case TInputSavedStarGiftSlug s:
            {
                if (string.IsNullOrEmpty(s.Slug))
                {
                    RpcErrors.RpcErrors400.StargiftSlugInvalid.ThrowRpcError();
                }

                var doc = await Saved.Find(Builders<SavedStarGiftDocument>.Filter.Eq(d => d.UniqueSlug, s.Slug) &
                                           Builders<SavedStarGiftDocument>.Filter.Eq(d => d.IsUnique, true))
                    .FirstOrDefaultAsync();
                if (doc == null)
                {
                    var exists = await mongoDatabase.GetCollection<UniqueStarGiftDocument>("unique-star-gifts")
                        .Find(d => d.Slug == s.Slug).AnyAsync();
                    if (!exists)
                    {
                        RpcErrors.RpcErrors400.StargiftSlugInvalid.ThrowRpcError();
                    }

                    return null;
                }

                if (doc.OwnerChannelId > 0)
                {
                    if (!await CanManageChannelAsync(input.UserId, doc.OwnerChannelId))
                    {
                        StarGiftErrors.OwnerInvalid();
                    }

                    return (doc, new StarGiftOwner(0, doc.OwnerChannelId, true));
                }

                if (doc.OwnerUserId != input.UserId)
                {
                    StarGiftErrors.OwnerInvalid();
                }

                return (doc, new StarGiftOwner(input.UserId, 0, true));
            }
            default:
                RpcErrors.RpcErrors400.StargiftInvalid.ThrowRpcError();
                return null;
        }
    }

    private static bool IsAdmin(IChannelReadModel channel, long userId) =>
        channel.CreatorId == userId ||
        channel.AdminList?.Any(a => a.UserId == userId && a.AdminRights.PostMessages) == true;
}
