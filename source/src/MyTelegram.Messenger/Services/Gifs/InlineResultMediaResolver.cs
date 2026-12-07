namespace MyTelegram.Messenger.Services.Gifs;

/// <summary>
/// Resolves the media an inline result refers to.
///
/// <para>Bots send results that <i>reference</i> media — <c>inputBotInlineResultDocument</c> carries an
/// <c>inputDocument</c>, <c>inputBotInlineResultPhoto</c> carries an <c>inputPhoto</c>, a generic
/// <c>inputBotInlineResult</c> carries a web document URL, and inline messages can carry geo/venue/contact
/// payloads. Both the answer the querying client receives and the message that is sent when a result is
/// picked need the resolved media.</para>
/// </summary>
public interface IInlineResultMediaResolver
{
    /// <summary>
    /// The document a result points at, for the copy of the result that goes back to the client.
    /// Returns null for results that do not reference a stored document.
    /// </summary>
    Task<TDocument?> ResolveDocumentAsync(IInputBotInlineResult result,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The photo a result points at, for the copy of the result that goes back to the client.
    /// Returns null for results that do not reference a stored photo.
    /// </summary>
    Task<IPhoto?> ResolvePhotoAsync(IInputBotInlineResult result, int layer = 0,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The media to attach to the message when <paramref name="result"/> is sent. A GIF found through
    /// Tenor search is imported into this server at this point, since only then does it need to exist
    /// as a document. Returns null when the result carries no sendable media, in which case the caller
    /// sends the text of <c>send_message</c> alone.
    /// </summary>
    Task<IMessageMedia?> ResolveSendMediaAsync(long userId, IInputBotInlineResult result, int layer = 0,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public class InlineResultMediaResolver(
    IGifDocumentReader documentReader,
    ITenorGifImporter tenorImporter,
    IPhotoAppService photoAppService,
    ILayeredService<IPhotoConverter> photoLayeredService,
    ILogger<InlineResultMediaResolver> logger)
    : IInlineResultMediaResolver, ITransientDependency
{
    public async Task<TDocument?> ResolveDocumentAsync(IInputBotInlineResult result,
        CancellationToken cancellationToken = default)
    {
        if (result is not TInputBotInlineResultDocument { Document: TInputDocument inputDocument })
        {
            return null;
        }

        var document = await documentReader.GetAsync(inputDocument.Id, cancellationToken);
        if (document == null)
        {
            logger.LogWarning("Inline result references document {DocumentId}, which does not exist",
                inputDocument.Id);
            return null;
        }

        return documentReader.Map(document);
    }

    public async Task<IPhoto?> ResolvePhotoAsync(IInputBotInlineResult result, int layer = 0,
        CancellationToken cancellationToken = default)
    {
        if (result is not TInputBotInlineResultPhoto { Photo: TInputPhoto inputPhoto })
        {
            return null;
        }

        var photoReadModel = await photoAppService.GetAsync(inputPhoto.Id);
        if (photoReadModel == null)
        {
            logger.LogWarning("Inline result references photo {PhotoId}, which does not exist",
                inputPhoto.Id);
            return null;
        }

        return photoLayeredService.GetConverter(layer).ToPhoto(photoReadModel);
    }

    public async Task<IMessageMedia?> ResolveSendMediaAsync(long userId, IInputBotInlineResult result, int layer = 0,
        CancellationToken cancellationToken = default)
    {
        var document = await ResolveDocumentAsync(result, cancellationToken);
        if (document != null)
        {
            return new TMessageMediaDocument { Document = document };
        }

        var photo = await ResolvePhotoAsync(result, layer, cancellationToken);
        if (photo != null)
        {
            return new TMessageMediaPhoto { Photo = photo };
        }

        // A GIF from Tenor search: the result only referenced Tenor's URL, so the animation becomes a
        // document of this server now that it is actually being sent. That is also what makes it
        // saveable afterwards, since the saved-GIF list holds document ids.
        if (result is TInputBotInlineResult { Content: TInputWebDocument content } webResult &&
            string.Equals(content.MimeType, GifDocumentHelper.Mp4MimeType, StringComparison.OrdinalIgnoreCase))
        {
            var imported = await tenorImporter.ImportAsync(userId, webResult.Id, content.Url,
                ReadVideoInfo(content), cancellationToken);

            return imported == null ? null : new TMessageMediaDocument { Document = imported };
        }

        var sendMessage = result switch
        {
            TInputBotInlineResult r => r.SendMessage,
            TInputBotInlineResultPhoto r => r.SendMessage,
            TInputBotInlineResultDocument r => r.SendMessage,
            TInputBotInlineResultGame r => r.SendMessage,
            _ => null
        };

        switch (sendMessage)
        {
            case TInputBotInlineMessageMediaGeo geo:
            {
                var geoPoint = ToGeoPoint(geo.GeoPoint);
                if (geo.Period is > 0 and var period)
                {
                    return new TMessageMediaGeoLive
                    {
                        Geo = geoPoint,
                        Heading = geo.Heading,
                        Period = period,
                        ProximityNotificationRadius = geo.ProximityNotificationRadius
                    };
                }

                return new TMessageMediaGeo { Geo = geoPoint };
            }

            case TInputBotInlineMessageMediaVenue venue:
                return new TMessageMediaVenue
                {
                    Geo = ToGeoPoint(venue.GeoPoint),
                    Title = venue.Title ?? string.Empty,
                    Address = venue.Address ?? string.Empty,
                    Provider = venue.Provider ?? string.Empty,
                    VenueId = venue.VenueId ?? string.Empty,
                    VenueType = venue.VenueType ?? string.Empty
                };

            case TInputBotInlineMessageMediaContact contact:
                return new TMessageMediaContact
                {
                    PhoneNumber = contact.PhoneNumber ?? string.Empty,
                    FirstName = contact.FirstName ?? string.Empty,
                    LastName = contact.LastName ?? string.Empty,
                    Vcard = contact.Vcard ?? string.Empty,
                    UserId = 0
                };
        }

        return null;
    }

    private static IGeoPoint ToGeoPoint(IInputGeoPoint? input)
    {
        if (input is not TInputGeoPoint point)
        {
            return new TGeoPointEmpty();
        }

        return new TGeoPoint
        {
            Lat = point.Lat,
            Long = point.Long,
            AccessHash = 0,
            AccuracyRadius = point.AccuracyRadius
        };
    }

    /// <summary>
    /// Dimensions and duration as the answering bot reported them on the web document, so the import
    /// does not have to spawn ffprobe while the sender waits. Null when they are missing or nonsense,
    /// which puts the probe back.
    /// </summary>
    private static VideoProcessing.VideoInfo? ReadVideoInfo(TInputWebDocument content)
    {
        var video = content.Attributes?.OfType<TDocumentAttributeVideo>().FirstOrDefault();
        if (video is not { W: > 0, H: > 0 })
        {
            return null;
        }

        return new VideoProcessing.VideoInfo(video.W, video.H, (int)Math.Ceiling(video.Duration), "h264");
    }
}
