using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Messenger.Services.Entities;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Services.Bots;

public interface ILiveDraftService
{
    Task CheckRateAsync(IRequestInput input, Peer peer);
    Task<(ISendMessageAction Action, int? Topic)> PrepareAsync(IRequestInput input, RequestSetTyping request, Peer peer);
}

internal sealed class LiveDraftService(IConnectionMultiplexer redis, IBotForumDirectory forums, IRichMessageService rich,
    IMessageEntityService entities, IUserAppService users, IQueryProcessor queries, IAppConfigHelper config,
    IAccessHashHelper2 hashes, IFromMessagePeerResolver contexts, IPeerHelper peers) : ILiveDraftService, ITransientDependency
{
    // Redis TIME and a single sliding window keep command/query workers and all sender sessions in sync.
    internal const string RateScript = """
        local t = redis.call('TIME')
        local now = t[1]*1000 + math.floor(t[2]/1000)
        redis.call('ZREMRANGEBYSCORE',KEYS[1],'-inf',now-30000)
        if redis.call('ZSCORE',KEYS[1],ARGV[1]) then return 0 end
        local count = redis.call('ZCARD',KEYS[1])
        local wait = 0
        if count >= 40 then
          wait = redis.call('ZRANGE',KEYS[1],count-40,count-40,'WITHSCORES')[2]+30000-now
        end
        if count >= 20 then
          local recent = redis.call('ZRANGE',KEYS[1],count-20,count-20,'WITHSCORES')[2]
          wait = math.max(wait,recent+5000-now)
        end
        if wait > 0 then return math.ceil(wait/1000) end
        redis.call('ZADD',KEYS[1],now,ARGV[1]); redis.call('PEXPIRE',KEYS[1],30000)
        return 0
        """;

    public async Task CheckRateAsync(IRequestInput input, Peer peer)
    {
        var wait = (int)await redis.GetDatabase().ScriptEvaluateAsync(RateScript,
            [$"typing:{input.UserId}:{peer.PeerType}:{peer.PeerId}"], [$"{input.SessionId}:{input.ReqMsgId}"]);
        if (wait > 0) RpcErrors.RpcErrors420.FloodWaitX.ThrowRpcError(wait);
    }

    internal static bool IsLive(ISendMessageAction action) => action is TSendMessageTextDraftAction or TInputSendMessageRichMessageDraftAction
        or TSendMessageRichMessageDraftAction or TSendMessageStopDraftAction;

    public async Task<(ISendMessageAction Action, int? Topic)> PrepareAsync(IRequestInput input, RequestSetTyping request, Peer peer)
    {
        var topic = request.TopMsgId;
        var action = request.Action;
        if (!IsLive(action) && topic == null) return (action, null);
        await AiMessageAccess.ResolvePeerAsync(input, request.Peer, peers, hashes, contexts);
        var members = await users.GetListAsync([input.UserId, peer.PeerId]);
        var target = members.FirstOrDefault(u => u.UserId == peer.PeerId);
        var fromBot = members.Any(u => u.UserId == input.UserId && u.Bot);
        if (target == null || target.IsDeleted == true) RpcErrors.RpcErrors400.InputUserDeactivated.ThrowRpcError();
        if (target!.Bot && IsLive(action) && (fromBot || action is not TSendMessageStopDraftAction)) RpcErrors.RpcErrors400.UserIsBot.ThrowRpcError();
        if (fromBot && await queries.ProcessAsync(new GetDialogByIdQuery(DialogId.Create(input.UserId, peer).Value)) == null)
            RpcErrors.RpcErrors400.PeerIdInvalid.ThrowRpcError();
        if (topic.HasValue)
        {
            var dialog = await forums.GetAsync(input, request.Peer);
            var row = await forums.TopicAsync(dialog, topic.Value);
            topic = dialog.Roots(row).Remote;
        }
        if (action is TSendMessageTextDraftAction text)
        {
            if (string.IsNullOrEmpty(text.Text?.Text)) RpcErrors.RpcErrors400.MessageEmpty.ThrowRpcError();
            if (text.Text!.Text.Length > config.GetInt32Value("message_length_max", 4096)) RpcErrors.RpcErrors400.MessageTooLong.ThrowRpcError();
            text.Text = new TTextWithEntities { Text = text.Text.Text,
                Entities = (await entities.ProcessAsync(text.Text.Text, text.Text.Entities, peer, MessageEntityProcessingOptions.ValidateOnly)).Entities ?? [] };
        }
        else if (action is TInputSendMessageRichMessageDraftAction markup)
            action = new TSendMessageRichMessageDraftAction { RandomId = markup.RandomId, CanStop = markup.CanStop,
                KeepOnStop = markup.KeepOnStop, RichMessage = await rich.ResolveAsync(input, markup.RichMessage) };
        else if (action is TSendMessageRichMessageDraftAction) throw RichMarkup.Invalid();
        return (action, topic);
    }
}
