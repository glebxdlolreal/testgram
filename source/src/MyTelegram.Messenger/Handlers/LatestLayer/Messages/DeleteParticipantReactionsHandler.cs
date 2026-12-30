
namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// <see href="https://corefork.telegram.org/method/messages.deleteParticipantReactions"/>
/// </summary>
internal sealed class DeleteParticipantReactionsHandler(ReactionModerationService moderation)
    : RpcResultObjectHandler<RequestDeleteParticipantReactions, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, RequestDeleteParticipantReactions obj)
    {
        await moderation.RemoveAsync(input, obj.Peer, obj.Participant, null);
        return new TBoolTrue();
    }
}
