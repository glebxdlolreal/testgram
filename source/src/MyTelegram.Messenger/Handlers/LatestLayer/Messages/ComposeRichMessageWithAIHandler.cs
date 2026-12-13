using MyTelegram.Messenger.Services.Ai;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>Transform a rich message. See https://core.telegram.org/method/messages.composeRichMessageWithAI</summary>
internal sealed class ComposeRichMessageWithAIHandler(IAiTextService ai, IAiComposeTones tones, IAppConfigHelper config,
    IRichMessageService rich, IAiEditorQuota quota) : RpcResultObjectHandler<RequestComposeRichMessageWithAI, IComposedRichMessageWithAI>
{
    protected override async Task<IComposedRichMessageWithAI> HandleCoreAsync(IRequestInput input, RequestComposeRichMessageWithAI obj)
    {
        if (obj.Text == null) RpcErrors.RpcErrors400.InputTextEmpty.ThrowRpcError();
        var edit = await AiEdit.ResolveAsync(input, obj.Proofread, obj.Emojify, obj.TranslateToLang, obj.Tone, tones, config);
        var document = await rich.ResolveAsync(input, obj.Text!);
        var markup = new RichEditMarkup(document);
        return await quota.RunAsync<IComposedRichMessageWithAI>(input, async () => new TComposedRichMessageWithAI
        {
            Result = markup.Restore(await ai.ComposeRichAsync(markup.Encode(), "html", document.Rtl, obj.Text!.Noautolink, edit))
        });
    }
}
