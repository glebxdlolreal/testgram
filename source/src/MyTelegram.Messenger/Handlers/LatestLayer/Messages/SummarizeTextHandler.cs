using MyTelegram.Messenger.Services.Ai;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>Summarize a message visible to the caller. See https://corefork.telegram.org/method/messages.summarizeText</summary>
internal sealed class SummarizeTextHandler(IAiMessageAccess access, IAiTextService ai,
    IMessageConverterService converter, IAppConfigHelper config, ITranslationCache cache)
    : RpcResultObjectHandler<RequestSummarizeText, ITextWithEntities>
{
    protected override async Task<ITextWithEntities> HandleCoreAsync(IRequestInput input, RequestSummarizeText obj)
    {
        if (!config.GetBoolValue("summarize_enabled", true)) AiTextService.FeatureDisabledError.ThrowRpcError();
        var (_, rows) = await access.ReadAsync(input, obj.Peer, [obj.Id]);
        var message = rows[0];
        var text = message.Message;
        if (message.EncryptedData is { Length: > 0 } encrypted &&
            !converter.TryDecryptMessage(message.OwnerPeerId, message.MessageId, encrypted, out text))
            AiTextService.AiRequestFailedError.ThrowRpcError();
        if (string.IsNullOrWhiteSpace(text)) RpcErrors.RpcErrors400.MessageEmpty.ThrowRpcError();
        var language = string.IsNullOrWhiteSpace(obj.ToLang) ? SummaryLanguage.Detect(text) : obj.ToLang.Trim();
        var key = cache.BuildKey(text, null, "summary:" + language, obj.Tone, true);
        if (await cache.GetAsync(key) is { } hit) return new TTextWithEntities { Text = hit.Text, Entities = hit.Entities };
        var result = await ai.SummarizeAsync(text, language, obj.Tone);
        await cache.SetAsync(key, new TranslatedText(result.Text, result.Entities));
        return result;
    }
}
