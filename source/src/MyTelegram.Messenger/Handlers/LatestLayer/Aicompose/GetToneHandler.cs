using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Schema.AiCompose;

namespace MyTelegram.Messenger.Handlers.LatestLayer.AiCompose;

/// <summary>See https://corefork.telegram.org/method/aicompose.getTone</summary>
internal sealed class GetToneHandler(IAiComposeTones tones) : RpcResultObjectHandler<RequestGetTone, ITones>
{
    protected override Task<ITones> HandleCoreAsync(IRequestInput input, RequestGetTone obj) =>
        tones.GetAsync(input, obj.Tone, 0);
}
