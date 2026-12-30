using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Schema.AiCompose;

namespace MyTelegram.Messenger.Handlers.LatestLayer.AiCompose;

/// <summary>See https://corefork.telegram.org/method/aicompose.getTones</summary>
internal sealed class GetTonesHandler(IAiComposeTones tones) : RpcResultObjectHandler<RequestGetTones, ITones>
{
    protected override Task<ITones> HandleCoreAsync(IRequestInput input, RequestGetTones obj) =>
        tones.GetAsync(input, null, obj.Hash);
}
