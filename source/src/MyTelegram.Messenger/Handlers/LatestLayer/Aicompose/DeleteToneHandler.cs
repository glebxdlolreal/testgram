using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Schema.AiCompose;

namespace MyTelegram.Messenger.Handlers.LatestLayer.AiCompose;

/// <summary>See https://corefork.telegram.org/method/aicompose.deleteTone</summary>
internal sealed class DeleteToneHandler(IAiComposeTones tones) : RpcResultObjectHandler<RequestDeleteTone, IBool>
{
    protected override Task<IBool> HandleCoreAsync(IRequestInput input, RequestDeleteTone obj) =>
        tones.DeleteAsync(input, obj.Tone);
}
