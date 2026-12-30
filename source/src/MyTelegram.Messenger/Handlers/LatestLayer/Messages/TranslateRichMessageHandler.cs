using MyTelegram.Messenger.Services.Ai;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>Translate rich messages in request order. See https://corefork.telegram.org/method/messages.translateRichMessage</summary>
internal sealed class TranslateRichMessageHandler(IAiMessageAccess access, IMessageConverterService converter,
    IRichMessageService rich, IAiTextService ai) : RpcResultObjectHandler<RequestTranslateRichMessage, ITranslatedRichMessage>
{
    protected override async Task<ITranslatedRichMessage> HandleCoreAsync(IRequestInput input, RequestTranslateRichMessage obj)
    {
        if (string.IsNullOrWhiteSpace(obj.ToLang)) RpcErrors.RpcErrors400.ToLangInvalid.ThrowRpcError();
        if (obj.Text != null && (obj.Id != null || obj.Peer != null)) RpcErrors.RpcErrors400.MsgIdInvalid.ThrowRpcError();
        if ((obj.Id?.Count ?? obj.Text?.Count ?? 0) > 20) RpcErrors.RpcErrors400.InputTextTooLong.ThrowRpcError();
        List<TRichMessage> documents = [];
        if (obj.Id != null && obj.Peer != null)
        {
            var (_, rows) = await access.ReadAsync(input, obj.Peer, obj.Id);
            foreach (var row in rows)
            {
                var message = converter.ToMessage(input.UserId, row) as TMessage;
                documents.Add(message?.RichMessage as TRichMessage ?? throw RichMarkup.Invalid());
            }
        }
        else if (obj.Text != null)
            foreach (var text in obj.Text) documents.Add(await rich.ResolveAsync(input, text));
        if (documents.Count == 0) RpcErrors.RpcErrors400.InputTextEmpty.ThrowRpcError();
        var result = new TTranslatedRichMessage { Result = [] };
        var translated = new Dictionary<(string Html, bool Rtl, bool NoAutolink), TRichMessage>();
        var edit = new AiEdit(false, false, obj.ToLang, obj.Tone, null);
        for (var i = 0; i < documents.Count; i++)
        {
            var document = documents[i];
            var markup = new RichEditMarkup(document);
            var key = (Html: markup.Encode(), document.Rtl, NoAutolink: obj.Text?[i].Noautolink ?? false);
            if (!translated.TryGetValue(key, out var output))
            {
                output = await ai.ComposeRichAsync(key.Html, "html", key.Rtl, key.NoAutolink, edit);
                translated.Add(key, output);
            }
            // Restore mutates page blocks to reattach local media and mentions for this input.
            result.Result.Add(markup.Restore(output.ToBytes().ToTObject<TRichMessage>()!));
        }
        return result;
    }
}
