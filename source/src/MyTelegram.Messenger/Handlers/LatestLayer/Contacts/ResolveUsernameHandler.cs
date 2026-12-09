using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Contacts;
/// <summary>
/// Resolve a @username to get peer info
/// Possible errors
/// Code Type Description
/// 400 CONNECTION_LAYER_INVALID Layer invalid.
/// 400 STARREF_EXPIRED The specified referral link is invalid.
/// 400 USERNAME_INVALID The provided username is not valid.
/// 400 USERNAME_NOT_OCCUPIED The provided username is not occupied.
/// <para><c>See <a href="https://corefork.telegram.org/method/contacts.resolveUsername"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class ResolveUsernameHandler(
    IQueryProcessor queryProcessor,
    IChatConverterService chatConverterService,
    IUserConverterService userConverterService,
    IUserAppService userAppService,
    IChannelAppService channelAppService,
    IPhotoAppService photoAppService,
    IUsernameHelper usernameHelper,
    IMongoDatabase mongoDatabase) : RpcResultObjectHandler<MyTelegram.Schema.Contacts.RequestResolveUsername, MyTelegram.Schema.Contacts.IResolvedPeer>
{
    protected override async Task<IResolvedPeer> HandleCoreAsync(IRequestInput input, RequestResolveUsername obj)
    {
        var username = obj.Username?.Trim().TrimStart('@') ?? string.Empty;
        if (string.IsNullOrEmpty(username))
        {
            RpcErrors.RpcErrors400.UsernameInvalid.ThrowRpcError();
        }

        // Handle affiliate link referer parameter
        if (!string.IsNullOrEmpty(obj.Referer))
        {
            await ProcessAffiliateReferralAsync(input.UserId, username, obj.Referer);
        }

        var normalized = username.ToLowerInvariant();
        var userNameReadModel = await queryProcessor.ProcessAsync(new GetUserNameByNameQuery(normalized), default);
        if (userNameReadModel != null)
        {
            switch (userNameReadModel.PeerType)
            {
                case PeerType.User:
                    // A collectible that has not been activated is visible to its owner only.
                    // See https://corefork.telegram.org/api/fragment
                    if (userNameReadModel.PeerId != input.UserId &&
                        (await userAppService.GetAsync((long?)userNameReadModel.PeerId))?.Usernames.IsDisabledCollectible(username) == true)
                    {
                        break;
                    }

                    var user = await userConverterService.GetUserAsync(input, userNameReadModel.PeerId, false, false, input.Layer);
                    return new TResolvedPeer
                    {
                        Chats = new TVector<IChat>(),
                        Peer = new TPeerUser
                        {
                            UserId = userNameReadModel.PeerId
                        },
                        Users = new TVector<IUser>(user)
                    };
                case PeerType.Channel:
                    {
                        var channelReadModel = await channelAppService.GetAsync(userNameReadModel.PeerId);
                        if (channelReadModel != null &&
                            !channelReadModel.IsDeleted &&
                            (channelReadModel.CreatorId == input.UserId ||
                             !channelReadModel.Usernames.IsDisabledCollectible(username)))
                        {
                            var photoReadModel = await photoAppService.GetAsync(channelReadModel.PhotoId);
                            var channelMemberReadModel = await queryProcessor.ProcessAsync(new GetChannelMemberByUserIdQuery(channelReadModel.ChannelId, input.UserId));
                            return new TResolvedPeer
                            {
                                Chats = new TVector<IChat>(chatConverterService.ToChannel(input, channelReadModel, photoReadModel, channelMemberReadModel, channelMemberReadModel?.Left ?? true, input.Layer)),
                                Peer = new TPeerChannel
                                {
                                    ChannelId = userNameReadModel.PeerId
                                },
                                Users = new TVector<IUser>()
                            };
                        }
                    }

                    break;
                default:
                    throw new ArgumentOutOfRangeException($"Unknown PeerType: {userNameReadModel.PeerType}");
            }
        }

        if (!usernameHelper.IsValidUsername(normalized))
        {
            RpcErrors.RpcErrors400.UsernameInvalid.ThrowRpcError();
        }

        RpcErrors.RpcErrors400.UsernameNotOccupied.ThrowRpcError();
        return null!;
    }

    private async Task ProcessAffiliateReferralAsync(long userId, string? botUsername, string referer)
    {
        try
        {
            // Extract link_id from referer (stripping query params and Telegram's "_tgr_" prefix)
            var linkId = StarRefAffiliateHelper.ExtractLinkId(referer);
            if (string.IsNullOrEmpty(linkId))
            {
                RpcErrors.RpcErrors400.StarrefExpired.ThrowRpcError();
                return;
            }

            // Find the affiliate connection by link_id
            var connectionsCol = mongoDatabase.GetCollection<BsonDocument>("connected_star_ref_bots");
            var filter = Builders<BsonDocument>.Filter.Eq("link_id", linkId);
            var connection = await connectionsCol.Find(filter).FirstOrDefaultAsync();

            if (connection == null)
            {
                // Link not found or expired
                RpcErrors.RpcErrors400.StarrefExpired.ThrowRpcError();
                return;
            }

            // Check if link is revoked
            if (connection.Contains("revoked") && connection["revoked"].AsBoolean)
            {
                RpcErrors.RpcErrors400.StarrefExpired.ThrowRpcError();
                return;
            }

            var botId = StarRefAffiliateHelper.ReadInt64(connection, "bot_id");
            var affiliatePeerId = StarRefAffiliateHelper.ReadInt64(connection, "peer_id");
            var rawPeerType = (PeerType)(int)StarRefAffiliateHelper.ReadInt64(connection, "peer_type");
            var affiliatePeerType = rawPeerType == PeerType.Channel ? PeerType.Channel : PeerType.User;
            var commissionPermille = (int)StarRefAffiliateHelper.ReadInt64(connection, "commission_permille");
            var durationMonths = (int)StarRefAffiliateHelper.ReadInt64(connection, "duration_months");

            // Check if user already used this bot (first-time referral only)
            var userBotsCol = mongoDatabase.GetCollection<BsonDocument>("user_bot_starts");
            var userBotFilter = Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("user_id", userId),
                Builders<BsonDocument>.Filter.Eq("bot_id", botId)
            );
            var existingStart = await userBotsCol.Find(userBotFilter).FirstOrDefaultAsync();

            if (existingStart != null)
            {
                // User already started this bot before - not a valid referral
                return;
            }

            // Record the referral with aligned schema fields and explicit revoked=false
            var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var referralDoc = new BsonDocument
            {
                ["_id"] = $"referral-{userId}-{botId}",
                ["user_id"] = userId,
                ["bot_id"] = botId,
                ["affiliate_peer_id"] = affiliatePeerId,
                ["affiliate_peer_type"] = (int)affiliatePeerType,
                ["peer_user_id"] = affiliatePeerType == PeerType.User ? (BsonValue)affiliatePeerId : BsonNull.Value,
                ["peer_channel_id"] = affiliatePeerType == PeerType.Channel ? (BsonValue)affiliatePeerId : BsonNull.Value,
                ["link_id"] = linkId,
                ["date"] = now,
                ["commission_permille"] = commissionPermille,
                ["duration_months"] = durationMonths,
                ["expires_at"] = durationMonths > 0
                    ? now + (durationMonths * 30 * 24 * 60 * 60)
                    : 0, // 0 = no expiration
                ["revoked"] = false
            };

            var referralsCol = mongoDatabase.GetCollection<BsonDocument>("star_referrals");
            await referralsCol.InsertOneAsync(referralDoc);

            // Update connection statistics
            var update = Builders<BsonDocument>.Update.Inc("participants", 1);
            await connectionsCol.UpdateOneAsync(filter, update);

            // Mark that user started this bot
            await userBotsCol.InsertOneAsync(new BsonDocument
            {
                ["_id"] = $"userbot-{userId}-{botId}",
                ["user_id"] = userId,
                ["bot_id"] = botId,
                ["date"] = now
            });
        }
        catch (RpcException)
        {
            throw; // Re-throw RPC errors
        }
        catch (Exception)
        {
            // Silently ignore other errors - don't break username resolution
        }
    }
}