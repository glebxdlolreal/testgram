using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Schema.AiCompose;

namespace MyTelegram.Messenger.Handlers.LatestLayer.AiCompose;

/// <summary>See https://corefork.telegram.org/method/aicompose.saveTone</summary>
internal sealed class SaveToneHandler(IAiComposeTones tones) : RpcResultObjectHandler<RequestSaveTone, IBool>
{
    protected override Task<IBool> HandleCoreAsync(IRequestInput input, RequestSaveTone obj) =>
        tones.SaveAsync(input, obj.Tone, obj.Unsave);
}
