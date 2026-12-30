using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Schema.AiCompose;

namespace MyTelegram.Messenger.Handlers.LatestLayer.AiCompose;

/// <summary>Synchronize a dialog's AI editor settings. See https://corefork.telegram.org/method/aicompose.setChatStyle</summary>
internal sealed class SetChatStyleHandler(IPeerHelper peers, IAccessHashHelper2 hashes, IAiComposeTones tones,
    ICommandBus commands, IChannelAppService channels, IFromMessagePeerResolver contexts)
    : RpcResultObjectHandler<RequestSetChatStyle, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestSetChatStyle obj)
    {
        var peer = await AiMessageAccess.ResolvePeerAsync(input, obj.Peer, peers, hashes, contexts);
        if (peer.PeerType is PeerType.Channel or PeerType.Chat)
        {
            var channel = await channels.GetAsync((long?)peer.PeerId);
            if (channel == null || !await channels.HasReadAccessAsync(input.UserId, channel))
                RpcErrors.RpcErrors400.ChannelPrivate.ThrowRpcError();
        }
        var style = obj.Style as TInputAiComposeStyle;
        if (style?.Tone is TInputAiComposeToneDefault builtin) await tones.GetAsync(input, builtin, 0);
        else if (style?.Tone is TInputAiComposeToneSlug or TInputAiComposeToneID)
        {
            // A saved style is synchronized between sessions. A slug resolves in every session.
            var catalog = (TTones)await tones.GetAsync(input, style.Tone, 0);
            style.Tone = new TInputAiComposeToneSlug { Slug = catalog.Tones.OfType<TAiComposeTone>().Single().Slug };
        }
        else if (style?.Tone != null) new RpcError(400, "AICOMPOSE_TONE_INVALID").ThrowRpcError();
        var empty = style == null || (!style.Proofread && !style.Emojify && style.Tone == null && string.IsNullOrEmpty(style.ToLang));
        await commands.PublishAsync(new SetChatStyleCommand(DialogId.Create(input.UserId, peer), input.ToRequestInfo(),
            input.UserId, peer, empty ? null : style.ToBytes(), CurrentDate));
        return new TBoolTrue();
    }
}
