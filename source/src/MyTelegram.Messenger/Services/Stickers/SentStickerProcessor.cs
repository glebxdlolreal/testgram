namespace MyTelegram.Messenger.Services.Stickers;

/// <summary>
/// The server-side half of the <c>update_stickersets_order</c> flag on the send methods: a sticker the user
/// just sent moves its set to the front of the panel.
///
/// <para>The flag is what the client sets when the sticker came from the panel rather than from a search or
/// a forward, and it expects the reorder to be remembered — the panel is re-read from
/// <c>messages.getAllStickers</c>, so a client that reordered only locally loses it on the next refresh.
/// The matching <c>updateMoveStickerSetToTop</c> tells the user's other sessions.</para>
/// See https://corefork.telegram.org/api/stickers#recent-stickersets
/// </summary>
public interface ISentStickerProcessor
{
    Task ProcessAsync(IRequestInput input, SendMessageInput message,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public class SentStickerProcessor(
    IStickerSetStore stickerSetStore,
    IInstalledStickerSetStore installedStickerSetStore,
    IStickerUpdateNotifier updateNotifier,
    ILogger<SentStickerProcessor> logger) : ISentStickerProcessor, ITransientDependency
{
    public async Task ProcessAsync(IRequestInput input, SendMessageInput message,
        CancellationToken cancellationToken = default)
    {
        if (message.Media is TMessageMediaDocument { Document: TDocument document } &&
            document.Attributes?.Any(attribute => attribute is
                TDocumentAttributeSticker { Stickerset: TInputStickerSetID } or
                TDocumentAttributeCustomEmoji { Stickerset: TInputStickerSetID }) == true)
        {
            await MoveToTopAsync(input, document.Id, null, cancellationToken);
        }

        var emojiIds = message.ProcessedEntities?.OfType<TMessageEntityCustomEmoji>()
            .Select(entity => entity.DocumentId).Distinct().ToList();
        if (emojiIds is { Count: > 0 })
        {
            await MoveToTopAsync(input, emojiIds[0], emojiIds, cancellationToken);
        }
    }

    private async Task MoveToTopAsync(IRequestInput input, long documentId, IReadOnlyList<long>? emojiIds,
        CancellationToken cancellationToken)
    {
        try
        {
            // The set is resolved from the document rather than from the attribute's id, because the id a
            // client echoes back arrives with a per-session access hash and may name a set it no longer has.
            var setDocument = await stickerSetStore.FindByDocumentIdAsync(documentId, cancellationToken);
            if (setDocument == null)
            {
                return;
            }

            var type = stickerSetStore.GetStickerSetType(setDocument);
            if (emojiIds != null && (type != StickerSetType.CustomEmoji ||
                emojiIds.Count > 1 && !setDocument.GetInt64List("DocumentIds").ToHashSet().IsSupersetOf(emojiIds)))
            {
                return;
            }

            var setId = setDocument.GetInt64("StickerSetId");
            if (!await installedStickerSetStore.MoveToTopAsync(input.UserId, setId, cancellationToken))
            {
                // Not installed, or archived: there is no panel position to change.
                return;
            }

            await updateNotifier.NotifyMoveToTopAsync(input.UserId, type, setId, input.PermAuthKeyId);
        }
        catch (Exception exception)
        {
            // Reordering the panel must never cost the user their message.
            logger.LogWarning(exception, "Failed to move sticker set of document {DocumentId} to top",
                documentId);
        }
    }
}
