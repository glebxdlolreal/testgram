using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Schema.AiCompose;

namespace MyTelegram.Messenger.Handlers.LatestLayer.AiCompose;

/// <summary>See https://corefork.telegram.org/method/aicompose.updateTone</summary>
internal sealed class UpdateToneHandler(IAiComposeTones tones) : RpcResultObjectHandler<RequestUpdateTone, IAiComposeTone>
{
    protected override Task<IAiComposeTone> HandleCoreAsync(IRequestInput input, RequestUpdateTone obj) =>
        tones.UpdateAsync(input, obj);
}
