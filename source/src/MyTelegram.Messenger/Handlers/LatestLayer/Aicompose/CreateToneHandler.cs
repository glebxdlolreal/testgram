using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Schema.AiCompose;

namespace MyTelegram.Messenger.Handlers.LatestLayer.AiCompose;

/// <summary>See https://corefork.telegram.org/method/aicompose.createTone</summary>
internal sealed class CreateToneHandler(IAiComposeTones tones) : RpcResultObjectHandler<RequestCreateTone, IAiComposeTone>
{
    protected override Task<IAiComposeTone> HandleCoreAsync(IRequestInput input, RequestCreateTone obj) =>
        tones.CreateAsync(input, obj);
}
