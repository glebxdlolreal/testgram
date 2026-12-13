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
    IAiComposeTones tones, IAppConfigHelper config, IAiEditorQuota quota)
    : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestComposeMessageWithAI, MyTelegram.Schema.Messages.IComposedMessageWithAI>
{
    protected override async Task<Schema.Messages.IComposedMessageWithAI> HandleCoreAsync(IRequestInput input,
        Schema.Messages.RequestComposeMessageWithAI obj)
    {
        if (string.IsNullOrWhiteSpace(obj.Text?.Text)) RpcErrors.RpcErrors400.InputTextEmpty.ThrowRpcError();
        MessageEntityValidator.Validate(obj.Text!.Text, obj.Text.Entities);
        var edit = await AiEdit.ResolveAsync(input, obj.Proofread, obj.Emojify, obj.TranslateToLang, obj.Tone, tones, config);
        return await quota.RunAsync(input, () => aiTextService.ComposeAsync(obj.Text, edit));
    }
}
