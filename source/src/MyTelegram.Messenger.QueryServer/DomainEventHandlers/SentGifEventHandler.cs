using MyTelegram.Messenger.Services.Gifs;

namespace MyTelegram.Messenger.QueryServer.DomainEventHandlers;

public sealed class SentGifEventHandler(
    ISavedGifStore savedGifStore,
    ISavedGifLimitResolver limitResolver,
    ISavedGifUpdateNotifier updateNotifier,
    ILogger<SentGifEventHandler> logger)
    : ISubscribeSynchronousTo<SendMessageSaga, SendMessageSagaId, SendOutboxMessageCompletedSagaEvent>
{
    public async Task HandleAsync(
        IDomainEvent<SendMessageSaga, SendMessageSagaId, SendOutboxMessageCompletedSagaEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var sent = domainEvent.AggregateEvent;
        var request = sent.RequestInfo;
        if (sent.IsSendQuickReplyMessages || request.UserId <= 0)
        {
            return;
        }

        int? limit = null;
        var changed = false;
        foreach (var item in sent.MessageItems)
        {
            if (item.MessageType != MessageType.Gif || item.SendMessageType != SendMessageType.Media ||
                item.SenderUserId != request.UserId || item.MessageSubType != MessageSubType.Normal ||
                item.FwdHeader != null)
            {
                continue;
            }

            var document = GifDocumentHelper.GetDocument(item.Media);
            if (document == null || !GifDocumentHelper.IsAnimatedMp4(document))
            {
                continue;
            }

            try
            {
                limit ??= await limitResolver.GetLimitAsync(request.UserId);
                await savedGifStore.AddAsync(request.UserId, document.Id, limit.Value, cancellationToken);
                changed = true;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to save sent GIF {DocumentId} for user {UserId}", document.Id, request.UserId);
            }
        }

        if (changed)
        {
            try
            {
                await updateNotifier.NotifyAsync(request.UserId, request.PermAuthKeyId);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to notify user {UserId} about saved GIFs", request.UserId);
            }
        }
    }
}
