
namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;

/// <summary>
/// <see href="https://corefork.telegram.org/method/messages.deleteParticipantReaction"/>
/// </summary>
internal sealed class DeleteParticipantReactionHandler(ReactionModerationService moderation)
    : RpcResultObjectHandler<RequestDeleteParticipantReaction, IUpdates>
{
    protected override async Task<IUpdates> HandleCoreAsync(IRequestInput input, RequestDeleteParticipantReaction obj)
    {
        await moderation.RemoveAsync(input, obj.Peer, obj.Participant, obj.MsgId);
        return null!; // ReactionDomainEventHandler returns the updated counts.
    }
}
