using MongoDB.Bson;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Wallets;
using MyTelegram.Messenger.Services.Widgets;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.getProfileWidgetQueryAnswer" /> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ?] [Bot ?] [Anonymous ?]
/// </remarks>
internal sealed class GetProfileWidgetQueryAnswerHandler(
    IUserAppService userAppService,
    IAccessHashHelper2 accessHashHelper,
    IPeerHelper peerHelper,
    IFromMessagePeerResolver fromMessagePeerResolver,
    IBotUpdatesSender botUpdatesSender,
    WalletService walletService,
    IOptions<WidgetQueryValidationOptions> widgetOptions,
    ILogger<GetProfileWidgetQueryAnswerHandler> logger)
    : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestGetProfileWidgetQueryAnswer, MyTelegram.Schema.Messages.IBotWidgetQueryAnswer>
{
    private const string PendingCollection = "pending_profile_widget_queries";

    protected override async Task<MyTelegram.Schema.Messages.IBotWidgetQueryAnswer> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Bots.RequestGetProfileWidgetQueryAnswer obj)
    {
        if (obj.Data.Length is < 1 or > 64)
            RpcErrors.RpcErrors400.DataInvalid.ThrowRpcError();

        var botId = await ResolveUserIdAsync(input, obj.Bot);
        if (await userAppService.GetAsync(botId) is not { Bot: true, IsDeleted: not true })
            RpcErrors.RpcErrors400.BotInvalid.ThrowRpcError();
        var walletCard = WidgetQueryValidation.Validate(obj.QueryType, botId, widgetOptions.Value.SignDomainTemplate)
            ? await walletService.GetCardAsync(input.UserId)
            : null;

        var queryId = Random.Shared.NextInt64(1, long.MaxValue);
        var update = new TUpdateBotProfileWidgetQuery
        {
            QueryId = queryId,
            QueryType = obj.QueryType,
            UserId = input.UserId,
            Data = obj.Data,
            WalletCard = walletCard
        };
        var result = await botUpdatesSender.SendQueryAndWaitAsync(
            PendingCollection,
            queryId,
            botId,
            update,
            new BsonDocument { ["user_id"] = input.UserId });
        if (!result.Success || result.Document == null)
        {
            logger.LogWarning("Bot did not answer profile widget query: botId={BotId} queryId={QueryId}", botId, queryId);
            new RpcError(400, "BOT_RESPONSE_TIMEOUT").ThrowRpcError();
        }

        var answer = result.Document.TryGetValue("result", out var value) && value.IsString ? value.AsString : null;
        return new MyTelegram.Schema.Messages.TBotWidgetQueryAnswer { Result = answer };
    }

    private async Task<long> ResolveUserIdAsync(IRequestInput input, IInputUser user)
    {
        switch (user)
        {
            case TInputUserSelf:
                return input.UserId;
            case TInputUser value:
                await accessHashHelper.CheckAccessHashAsync(input, value.UserId, value.AccessHash, AccessHashType.User);
                return value.UserId;
            case TInputUserFromMessage from:
                return await fromMessagePeerResolver.ResolveUserIdAsync(input, from.Peer, from.MsgId, from.UserId);
            default:
                var peer = peerHelper.GetPeer(user, input.UserId);
                if (peer is not { PeerType: PeerType.User, PeerId: > 0 })
                {
                    RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
                }

                return peer.PeerId;
        }
    }
}
