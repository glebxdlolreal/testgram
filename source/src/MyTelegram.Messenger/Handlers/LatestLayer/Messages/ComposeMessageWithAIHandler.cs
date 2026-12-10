using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Messenger.Services.Entities;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// Compose, proofread, translate, restyle, or emojify a message using AI.
/// Possible errors
/// Code Type Description
/// 400 ENTITY_BOUNDS_INVALID A specified entity offset or length is invalid.
/// 400 FEATURE_DISABLED AI composition is disabled or not configured on this server.
/// 400 INPUT_TEXT_EMPTY The specified text is empty.
/// 400 INPUT_TEXT_TOO_LONG The specified text is too long.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.composeMessageWithAI"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✔] [Bot ✖] [Anonymous ✖]
/// </remarks>
internal sealed class ComposeMessageWithAIHandler(
    IAiTextService aiTextService,
    IAppConfigHelper? appConfigHelper = null)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestComposeMessageWithAI, MyTelegram.Schema.Messages.IComposedMessageWithAI>
{
    private const int DefaultTonePromptLengthMax = 1024;

    protected override async Task<MyTelegram.Schema.Messages.IComposedMessageWithAI> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Messages.RequestComposeMessageWithAI obj)
    {
        if (obj.Text == null || string.IsNullOrWhiteSpace(obj.Text.Text))
        {
            RpcErrors.RpcErrors400.InputTextEmpty.ThrowRpcError();
        }

        MessageEntityValidator.Validate(obj.Text!.Text, obj.Text.Entities);

        if (obj.Tone is TInputAiComposeToneSingleUse { CustomPrompt: { Length: > 0 } customPrompt })
        {
            var promptLimit = appConfigHelper?.GetInt32Value("aicompose_tone_prompt_length_max", DefaultTonePromptLengthMax)
                              ?? DefaultTonePromptLengthMax;
            if (customPrompt.Length > promptLimit)
            {
                RpcErrors.RpcErrors400.InputTextTooLong.ThrowRpcError();
            }
        }

        var tone = obj.Tone switch
        {
            TInputAiComposeToneDefault d => d.Tone,
            TInputAiComposeToneSlug s => s.Slug,
            TInputAiComposeToneSingleUse su => su.CustomPrompt,
            TInputAiComposeToneID id => id.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => null
        };

        return await aiTextService.ComposeAsync(
            obj.Text.Text,
            obj.Proofread,
            obj.Emojify,
            obj.TranslateToLang,
            tone);
    }
}
