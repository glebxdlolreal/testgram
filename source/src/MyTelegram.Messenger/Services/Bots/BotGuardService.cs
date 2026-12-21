using System.Security.Cryptography;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Helpers;
using MyTelegram.Messenger.Services.Premium;
using MyTelegram.Messenger.Services.StarsSubscriptions;
using StackExchange.Redis;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace MyTelegram.Messenger.Services.Bots;

/// <summary>Correlates a join with the designated administrator and, optionally, a private Mini App.</summary>
internal sealed class BotGuardService(IMongoDatabase database, IConnectionMultiplexer redis, IQueryProcessor queries,
    IBotUpdatesSender updates, IUserConverterService users, IObjectMessageSender sender, ICommandBus commands,
    IPremiumLimitGuard limits, IStarsSubscriptionService subscriptions, IChatInvitePeekService peeks,
    IWebViewSessionStore webViews) : ITransientDependency
{
    private const string Pending = "pending_guard_queries";
    private sealed record Challenge(long Bot, long User, long Channel, long? Invite, string Url);
    private static string Key(long query) => $"guard:web:{query}";

    internal static bool IsGuard(IChannelReadModel group, long bot) =>
        !group.IsDeleted && !group.Broadcast && !group.IsMonoforum &&
        group.AdminList.Any(admin => admin.UserId == bot && admin.AdminRights.InviteUsers);

    internal static bool ValidUrl(string? url) => url is { Length: > 0 and <= 2048 } &&
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
        uri.UserInfo.Length == 0 && !url.Any(char.IsControl) && !url.Contains('\\');

    private async Task<bool> ActiveAsync(IChannelReadModel group, long bot, long applicant)
    {
        if (!IsGuard(group, bot)) return false;
        var settings = await database.GetCollection<BsonDocument>("botfather-bot-state")
            .Find(new BsonDocument { ["BotUserId"] = bot, ["Guard"] = true })
            .Project(Builders<BsonDocument>.Projection.Include("OwnerId").Include("AccessRestricted").Include("AccessUsers"))
            .FirstOrDefaultAsync();
        return settings != null && BotCommunication.Allows(settings, applicant) &&
            await queries.ProcessAsync(new GetChannelMemberByUserIdQuery(group.ChannelId, bot)) is { Left: false, Kicked: false };
    }

    private async Task CheckApplicantAsync(long channel, long user)
    {
        var member = await queries.ProcessAsync(new GetChannelMemberByUserIdQuery(channel, user));
        if (member is { Left: false, Kicked: false } || BannedRightsHelper.IsCurrentlyKicked(member, DateTime.UtcNow.ToTimestamp()) ||
            await queries.ProcessAsync(new GetJoinRequestQuery(channel, user)) is { IsJoinRequestProcessed: false })
            RpcErrors.RpcErrors400.QueryIdInvalid.ThrowRpcError();
    }

    // No guard, a disconnected guard or a timeout leaves the request with human administrators.
    internal async Task<(bool Approved, Schema.Messages.IChatInviteJoinResult? View)> AskAsync(IRequestInput input, IChannelReadModel group,
        long? inviteId, Schema.IExportedChatInvite invite)
    {
        if (group.GuardBotId is not long bot || !await ActiveAsync(group, bot, input.UserId))
            return (false, null);
        var user = await queries.ProcessAsync(new GetUserByIdQuery(input.UserId));
        if (user == null || user.Bot || user.IsDeleted == true) RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        var query = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8)) | 1;
        var answer = await updates.SendQueryAndWaitAsync(Pending, query, bot, new TUpdateBotChatInviteRequester
        {
            QueryId = query, Peer = group.ChannelId.ToChannelPeer().ToPeer(), UserId = input.UserId,
            Date = DateTime.UtcNow.ToTimestamp(), About = user!.About ?? "", Invite = invite
        });
        await CheckApplicantAsync(group.ChannelId, input.UserId);
        if (!answer.Success || answer.Document == null) return (false, null);
        var current = await queries.ProcessAsync(new GetChannelByIdQuery(group.ChannelId));
        if (current is not { JoinRequest: true } || current.GuardBotId != bot || !await ActiveAsync(current, bot, input.UserId))
            RpcErrors.RpcErrors400.QueryIdInvalid.ThrowRpcError();
        switch (answer.Document["decision"].AsString)
        {
            case "approve": return (true, null);
            case "queue": return (false, null);
            case "web":
                var url = answer.Document["url"].AsString;
                var challenge = new Challenge(bot, input.UserId, group.ChannelId, inviteId, url);
                var view = new Schema.Messages.TChatInviteJoinResultWebView
                {
                    BotId = bot, QueryId = query, Users = [await users.GetUserAsync(input, bot)]
                };
                if (!await redis.GetDatabase().StringSetAsync(Key(query), JsonSerializer.Serialize(challenge),
                        TimeSpan.FromMinutes(10), keepTtl: false, when: When.NotExists))
                    RpcErrors.RpcErrors400.QueryIdInvalid.ThrowRpcError();
                // The gateway normalizes invokeWithLayer to 237. Layer 227 clients have no
                // requestChatJoinWebView RPC, so the first answer must include the signed launch URL.
                var layer = input.Layer;
                if (layer == Layers.LayerLatest && input.AuthKeyId != 0)
                {
                    var negotiated = await redis.GetDatabase().StringGetAsync($"gateway:layer:ak:{input.AuthKeyId:x}");
                    if (negotiated.TryParse(out int actual)) layer = actual;
                }
                if (layer == 227)
                {
                    var launch = await OpenAsync(input, query);
                    return (false, new Converters.Layer227.ChatInviteJoinResultWebView
                    {
                        BotId = bot, WebView = launch, Users = view.Users
                    });
                }
                return (false, view);
            default: throw new RpcException(new RpcError(400, "INVITE_REQUEST_DECLINED"));
        }
    }

    private async Task<(Challenge Challenge, IChannelReadModel Group, RedisValue Raw)> LoadAsync(long query, long caller, bool bot)
    {
        var raw = await redis.GetDatabase().StringGetAsync(Key(query));
        var state = raw.IsNull ? null : JsonSerializer.Deserialize<Challenge>(raw.ToString());
        if (state == null || (bot ? state.Bot : state.User) != caller) RpcErrors.RpcErrors400.QueryIdInvalid.ThrowRpcError();
        var group = await queries.ProcessAsync(new GetChannelByIdQuery(state!.Channel));
        if (group is not { JoinRequest: true } || group.GuardBotId != state.Bot || !await ActiveAsync(group, state.Bot, state.User))
            RpcErrors.RpcErrors400.QueryIdInvalid.ThrowRpcError();
        return (state, group!, raw);
    }

    internal async Task<TWebViewResultUrl> OpenAsync(IRequestInput input, long query)
    {
        var (state, _, _) = await LoadAsync(query, input.UserId, false);
        var user = await queries.ProcessAsync(new GetUserByIdQuery(input.UserId));
        var (token, sameOrigin) = await webViews.GetLaunchSettingsAsync(state.Bot);
        if (user == null || user.IsDeleted == true || token == null) RpcErrors.RpcErrors400.BotWebviewDisabled.ThrowRpcError();
        var data = WebAppInitDataBuilder.BuildInitData(user!, DateTime.UtcNow.ToTimestamp(), token, query,
            "supergroup", WebAppInitDataBuilder.ComputeChatInstance(state.Bot, state.Channel.ToChannelPeer(), token));
        return new TWebViewResultUrl { QueryId = query, Fullsize = true, SameOrigin = sameOrigin,
            Url = WebAppInitDataBuilder.AppendInitDataFragment(state.Url, data) };
    }

    internal async Task DecideAsync(long bot, long query, IJoinChatBotResult result)
    {
        if (!BotCommunication.IsBot(bot)) RpcErrors.RpcErrors400.UserBotRequired.ThrowRpcError();
        var url = (result as TJoinChatBotResultWebView)?.Url;
        if (result is TJoinChatBotResultWebView && !ValidUrl(url)) RpcErrors.RpcErrors400.UrlInvalid.ThrowRpcError();
        var decision = result switch
        {
            TJoinChatBotResultApproved => "approve", TJoinChatBotResultDeclined => "decline",
            TJoinChatBotResultQueued => "queue", TJoinChatBotResultWebView => "web",
            _ => throw new RpcException(RpcErrors.RpcErrors400.QueryIdInvalid)
        };
        var now = DateTime.UtcNow.ToTimestamp();
        var written = await database.GetCollection<BsonDocument>(Pending).UpdateOneAsync(
            new BsonDocument { ["_id"] = $"{Pending}-{query}", ["bot_id"] = bot, ["responded_at"] = 0,
                ["created_at"] = new BsonDocument("$gte", now - (int)BotUpdatesSender.DefaultTimeout.TotalSeconds) },
            Builders<BsonDocument>.Update.Set("responded_at", now).Set("success", true)
                .Set("decision", decision).Set("url", url ?? ""));
        if (written.MatchedCount == 1) return;
        if (decision == "web") RpcErrors.RpcErrors400.QueryIdInvalid.ThrowRpcError();
        var (state, group, raw) = await LoadAsync(query, bot, true);
        await CheckApplicantAsync(state.Channel, state.User);
        var approve = decision == "approve";
        if (approve) await limits.EnsureUserCanJoinChannelAsync(state.User);
        int? until = null;
        if (state.Invite is long inviteId)
        {
            var invite = await queries.ProcessAsync(new GetChatInviteByInviteIdQuery(state.Channel, inviteId));
            if (invite == null || invite.Revoked || invite.ExpireDate is > 0 && invite.ExpireDate < now ||
                invite.UsageLimit > 0 && invite.Usage >= invite.UsageLimit || !group.AdminList.Any(a => a.UserId == invite.AdminId))
                RpcErrors.RpcErrors400.InviteHashExpired.ThrowRpcError();
            if (invite!.SubscriptionPricingAmount > 0)
            {
                until = (await subscriptions.GetActiveSubscriptionAsync(state.User, state.Channel))?.UntilDate;
                if (until == null) RpcErrors.RpcErrors400.StarsPaymentRequired.ThrowRpcError();
            }
        }
        // Compare and delete only after binding both identities. An invalid caller cannot burn a challenge.
        if (!await redis.GetDatabase().LockReleaseAsync(Key(query), raw)) RpcErrors.RpcErrors400.QueryIdInvalid.ThrowRpcError();
        if (decision != "decline")
        {
            var request = RequestInfo.Empty with { UserId = state.User, RequestId = Guid.NewGuid(), Date = now, Layer = MyTelegramConsts.Layer };
            var min = group.HiddenPreHistory ? group.TopMessageId : 0;
            bool accepted;
            if (state.Invite is long id)
            {
                await peeks.RevokeAsync(state.User, state.Channel);
                accepted = (await commands.PublishAsync(new ImportChatInviteCommand(ChatInviteId.Create(state.Channel, id), request,
                    approve ? ChatInviteRequestState.NoApprovalRequired : ChatInviteRequestState.WaitingForApproval,
                    now, until, group.TopMessageId, min))).IsSuccess;
            }
            else if (approve)
                accepted = (await commands.PublishAsync(new StartJoinChannelCommand(TempId.New, request, state.Channel, false, group.TopMessageId, min))).IsSuccess;
            else
                accepted = (await commands.PublishAsync(new CreateJoinChannelRequestCommand(JoinChannelId.Create(state.Channel, state.User), request, state.Channel, null))).IsSuccess;
            if (!accepted) RpcErrors.RpcErrors500.ChatInvalid.ThrowRpcError();
            if (approve) await AdminLogHelper.LogParticipantJoin(database, state.Channel, state.User);
        }
        await sender.PushMessageToPeerAsync(new Peer(PeerType.User, state.User), new TUpdates
        {
            Date = now, Seq = 0, Users = [], Chats = [],
            Updates = [new TUpdateJoinChatWebViewDecision { QueryId = query, Peer = state.Channel.ToChannelPeer().ToPeer(), Result = result }]
        });
    }
}
