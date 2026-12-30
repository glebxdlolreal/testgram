using MyTelegram.Messenger.Services.Ai;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>Generate or edit a rich message. See https://corefork.telegram.org/method/messages.composeRichMessageWithAI</summary>
internal sealed class ComposeRichMessageWithAIHandler(IAiTextService ai, IAiComposeTones tones, IAppConfigHelper config,
    IRichMessageService rich, IAiEditorQuota quota) : RpcResultObjectHandler<RequestComposeRichMessageWithAI, IComposedRichMessageWithAI>
{
    protected override async Task<IComposedRichMessageWithAI> HandleCoreAsync(IRequestInput input, RequestComposeRichMessageWithAI obj)
    {
        if (obj.Text == null && (obj.Tone is not TInputAiComposeToneSingleUse single ||
            string.IsNullOrWhiteSpace(single.CustomPrompt)))
            RpcErrors.RpcErrors400.InputTextEmpty.ThrowRpcError();

        var edit = await AiEdit.ResolveAsync(input, obj.Proofread, obj.Emojify, obj.TranslateToLang, obj.Tone, tones, config);
        // The editor can send only an instruction. The provider also requires non-empty content,
        // so encode the validated prompt as plain text through the same HTML encoder as edits.
        var document = obj.Text != null ? await rich.ResolveAsync(input, obj.Text) : new TRichMessage
        {
            Blocks = [new TPageBlockParagraph { Text = new TTextPlain { Text = edit.SingleUsePrompt! } }],
            Documents = [], Photos = []
        };
        var markup = new RichEditMarkup(document);
        return await quota.RunAsync<IComposedRichMessageWithAI>(input, async () => new TComposedRichMessageWithAI
        {
            Result = markup.Restore(await ai.ComposeRichAsync(markup.Encode(), "html", document.Rtl, obj.Text?.Noautolink ?? false, edit))
        });
    }
}
