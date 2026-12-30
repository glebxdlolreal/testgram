using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Schema.AiCompose;

namespace MyTelegram.Messenger.Handlers.LatestLayer.AiCompose;

/// <summary>Preview a tone. See https://corefork.telegram.org/method/aicompose.getToneExample</summary>
internal sealed class GetToneExampleHandler(IAiComposeTones tones) : RpcResultObjectHandler<RequestGetToneExample, IAiComposeToneExample>
{
    protected override Task<IAiComposeToneExample> HandleCoreAsync(IRequestInput input, RequestGetToneExample obj) =>
        tones.ExampleAsync(input, obj.Tone, obj.Num);
}
