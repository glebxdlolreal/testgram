using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Payments;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Payments;

/// <summary>
/// Join a bot's affiliate program, becoming an affiliate.
/// Possible errors:
/// 400 BOT_INVALID The provided bot does not have an active affiliate program.
/// 400 PEER_ID_INVALID The provided affiliate peer is invalid or not owned by the caller.
/// 403 CHAT_ADMIN_REQUIRED You must be the creator or an admin with post rights in the channel.
/// <para><c>See <a href="https://corefork.telegram.org/method/payments.connectStarRefBot"/> </c></para>
/// </summary>
internal sealed class ConnectStarRefBotHandler(
    IMongoDatabase mongoDatabase,
    IPeerHelper peerHelper,
    IQueryProcessor queryProcessor,
    IUserConverterService userConverterService,
    IChannelAppService? channelAppService = null,
    IBotOwnershipChecker? botOwnershipChecker = null,
    IAccessHashHelper2? accessHashHelper = null,
    IAppConfigHelper? appConfigHelper = null,
    IOptionsMonitor<MyTelegramMessengerServerOptions>? serverOptions = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Payments.RequestConnectStarRefBot, MyTelegram.Schema.Payments.IConnectedStarRefBots>
{
    protected override async Task<MyTelegram.Schema.Payments.IConnectedStarRefBots> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Payments.RequestConnectStarRefBot obj)
    {
        if (appConfigHelper != null && !appConfigHelper.GetBoolValue("starref_connect_allowed", true))
        {
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
            return null!;
        }

        if (obj.Bot is not TInputUser botInput)
        {
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
            return null!;
        }

        if (accessHashHelper != null)
        {
            await accessHashHelper.CheckAccessHashAsync(input, botInput);
        }

        var peer = peerHelper.GetPeer(obj.Peer, input.UserId);
        if (peer == null)
        {
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            return null!;
        }

        await EnsureCallerControlsAffiliatePeerAsync(input, peer);

        var programsCol = mongoDatabase.GetCollection<BsonDocument>("star_ref_programs");
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var programFilter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("bot_id", botInput.UserId),
            Builders<BsonDocument>.Filter.Or(
                Builders<BsonDocument>.Filter.Not(Builders<BsonDocument>.Filter.Exists("end_date")),
                Builders<BsonDocument>.Filter.Eq("end_date", BsonNull.Value),
                Builders<BsonDocument>.Filter.Gt("end_date", now)
            )
        );
        var program = await programsCol.Find(programFilter).FirstOrDefaultAsync();
        if (program == null)
        {
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
            return null!;
        }

        var botUser = await queryProcessor.ProcessAsync(new GetUserByIdQuery(botInput.UserId));
        if (botUser == null || !botUser.Bot || string.IsNullOrEmpty(botUser.UserName))
        {
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
            return null!;
        }

        var prefixes = appConfigHelper?.GetStringListValue("starref_start_param_prefixes");
        var prefix = prefixes is { Count: > 0 } ? prefixes[0] : "_tgr_";
        var linkId = Guid.NewGuid().ToString("N")[..16];
        var url = TelegramDeepLinkHelper.GetBotStartLink(botUser.UserName, $"{prefix}{linkId}", serverOptions?.CurrentValue.JoinChatDomain);

        var normalizedPeerType = peer.PeerType == PeerType.Channel ? PeerType.Channel : PeerType.User;
        var commissionPermille = (int)StarRefAffiliateHelper.ReadInt64(program, "commission_permille");
        var durationMonths = (int)StarRefAffiliateHelper.ReadInt64(program, "duration_months");

        var connectionsCol = mongoDatabase.GetCollection<BsonDocument>("connected_star_ref_bots");
        await connectionsCol.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("peer_id", peer.PeerId),
                Builders<BsonDocument>.Filter.Eq("bot_id", botInput.UserId)
            ),
            new BsonDocument
            {
                ["_id"] = $"starref-{peer.PeerId}-{botInput.UserId}",
                ["peer_id"] = peer.PeerId,
                ["peer_type"] = (int)normalizedPeerType,
                ["bot_id"] = botInput.UserId,
                ["url"] = url,
                ["link_id"] = linkId,
                ["date"] = now,
                ["commission_permille"] = commissionPermille,
                ["duration_months"] = durationMonths,
                ["participants"] = 0,
                ["revenue"] = 0L,
                ["revoked"] = false
            },
            new ReplaceOptions { IsUpsert = true }
        );

        var users = await queryProcessor.ProcessAsync(new GetUsersByUserIdListQuery([botInput.UserId]));

        return new MyTelegram.Schema.Payments.TConnectedStarRefBots
        {
            Count = 1,
            ConnectedBots = new TVector<IConnectedBotStarRef>
            {
                new TConnectedBotStarRef
                {
                    Url = url,
                    Date = now,
                    BotId = botInput.UserId,
                    CommissionPermille = commissionPermille,
                    DurationMonths = durationMonths > 0 ? durationMonths : null,
                    Participants = 0,
                    Revenue = 0
                }
            },
            Users = new TVector<IUser>(users.Select(u => StarRefBotUserHelper.BuildBotUser(userConverterService, input, u)))
        };
    }

    private async Task EnsureCallerControlsAffiliatePeerAsync(IRequestInput input, Peer peer)
    {
        if (peer.PeerType == PeerType.Self || (peer.PeerType == PeerType.User && peer.PeerId == input.UserId))
        {
            return;
        }

        if (peer.PeerType == PeerType.User)
        {
            // A user may also connect an affiliate program on behalf of a bot they own.
            var owned = botOwnershipChecker != null
                ? await botOwnershipChecker.IsOwnerAsync(peer.PeerId, input.UserId)
                : await mongoDatabase.GetCollection<BsonDocument>("bot-owners")
                    .Find(Builders<BsonDocument>.Filter.Eq("BotId", peer.PeerId) &
                          Builders<BsonDocument>.Filter.Eq("OwnerId", input.UserId))
                    .Limit(1)
                    .AnyAsync();

            if (!owned)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
            }

            return;
        }

        if (peer.PeerType == PeerType.Channel)
        {
            var channel = channelAppService != null
                ? await channelAppService.GetAsync(peer.PeerId)
                : await queryProcessor.ProcessAsync(new GetChannelByIdQuery(peer.PeerId));

            if (channel == null || channel.IsDeleted)
            {
                RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                return;
            }

            var isAuthorized = channel.CreatorId == input.UserId ||
                               channel.AdminList.Any(a => a.UserId == input.UserId &&
                                                          (a.AdminRights.PostMessages || a.AdminRights.ChangeInfo));
            if (!isAuthorized)
            {
                RpcErrors.RpcErrors403.ChatAdminRequired.ThrowRpcError();
            }

            return;
        }

        RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
    }
}
