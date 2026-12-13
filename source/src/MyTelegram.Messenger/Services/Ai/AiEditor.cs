using System.Text;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Services.Ai;

public sealed record AiEdit(bool Proofread, bool Emojify, string? TranslateToLang, string? Tone, string? SingleUsePrompt)
{
    public bool ProofreadOnly => Proofread && !Emojify && TranslateToLang == null && Tone == null && SingleUsePrompt == null;

    internal static async Task<AiEdit> ResolveAsync(IRequestInput input, bool proofread, bool emojify,
        string? language, IInputAiComposeTone? reference, IAiComposeTones tones, IAppConfigHelper config)
    {
        string? tone = null, prompt = null;
        switch (reference)
        {
            case TInputAiComposeToneDefault builtin:
                tone = builtin.Tone;
                break;
            case TInputAiComposeToneSingleUse single:
                prompt = single.CustomPrompt?.Trim();
                if (string.IsNullOrEmpty(prompt) || prompt.EnumerateRunes().Count() >
                    config.GetInt32Value("aicompose_tone_prompt_length_max", 1024))
                    RpcErrors.RpcErrors400.InputTextTooLong.ThrowRpcError();
                break;
            case TInputAiComposeToneSlug or TInputAiComposeToneID:
                prompt = await tones.PromptAsync(input, reference);
                break;
        }
        language = string.IsNullOrWhiteSpace(language) ? null : language.Trim();
        if (!proofread && !emojify && language == null && prompt == null && tone == null)
            new RpcError(400, "AI_COMPOSE_TASK_MISSING").ThrowRpcError();
        return new(proofread, emojify, language, tone, prompt);
    }
}

public interface IAiEditorQuota
{
    Task<T> RunAsync<T>(IRequestInput input, Func<Task<T>> compose) where T : IObject;
}

internal sealed class AiEditorQuota(IConnectionMultiplexer redis, IUserAppService users)
    : IAiEditorQuota, ITransientDependency
{
    // A short lease occupies a slot while the HTTP call runs. A crashed worker frees its slot
    // automatically. Both RPCs share the completed count and the pending set for the UTC day.
    private const string Reserve = """
        local result = redis.call('GET', KEYS[3])
        if result then return {2, result} end
        local now = tonumber(redis.call('TIME')[1])
        redis.call('ZREMRANGEBYSCORE', KEYS[2], '-inf', now)
        if redis.call('ZSCORE', KEYS[2], ARGV[1]) then return {0} end
        if tonumber(redis.call('GET', KEYS[1]) or 0) + redis.call('ZCARD', KEYS[2]) >= tonumber(ARGV[3]) then return {-1} end
        redis.call('ZADD', KEYS[2], now + 150, ARGV[1])
        redis.call('EXPIRE', KEYS[2], 151)
        redis.call('SET', KEYS[4], ARGV[2], 'EX', 150)
        return {1}
        """;
    private const string Finish = """
        if redis.call('GET', KEYS[4]) ~= ARGV[2] then return 0 end
        redis.call('DEL', KEYS[4])
        redis.call('ZREM', KEYS[2], ARGV[1])
        if #ARGV == 4 then
          redis.call('INCR', KEYS[1])
          redis.call('EXPIREAT', KEYS[1], ARGV[4])
          redis.call('SET', KEYS[3], ARGV[3], 'EXAT', ARGV[4])
        end
        return 1
        """;

    public async Task<T> RunAsync<T>(IRequestInput input, Func<Task<T>> compose) where T : IObject
    {
        var day = DateTimeOffset.UtcNow.Date;
        var end = new DateTimeOffset(day.AddDays(1), TimeSpan.Zero).ToUnixTimeSeconds();
        var account = $"ai-editor:{{{input.UserId}}}";
        var request = $"{input.PermAuthKeyId}:{input.SessionId}:{input.ReqMsgId}";
        RedisKey[] keys = [$"{account}:used:{day:yyyyMMdd}", $"{account}:pending:{day:yyyyMMdd}",
            $"{account}:result:{request}", $"{account}:lease:{request}"];
        var lease = Guid.NewGuid().ToString("N");
        var premium = (await users.GetAsync(input.UserId))?.Premium == true;
        var db = redis.GetDatabase();
        while (true)
        {
            var reply = (RedisResult[])(await db.ScriptEvaluateAsync(Reserve, keys,
                [request, lease, premium ? 500 : 10]))!;
            switch ((int)reply[0])
            {
                case 2:
                    ReadOnlyMemory<byte> bytes = (byte[])reply[1]!;
                    return bytes.Read<T>();
                case -1:
                    if (!premium) new RpcError(400, "AICOMPOSE_FLOOD_PREMIUM").ThrowRpcError();
                    RpcErrors.RpcErrors420.FloodWaitX.ThrowRpcError((int)Math.Max(1, end - DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
                    break;
                case 0:
                    await Task.Delay(200);
                    continue;
            }
            break;
        }

        try
        {
            var result = await compose();
            await db.ScriptEvaluateAsync(Finish, keys, [request, lease, result.ToBytes(), end + 300]);
            return result;
        }
        catch
        {
            await db.ScriptEvaluateAsync(Finish, keys, [request, lease]);
            throw;
        }
    }
}
