using MyTelegram.Schema;
using System.Text;

namespace MyTelegram.Messenger.Services.Bots;

/// <summary>
/// Converts the bot-supplied <c>inputBotInlineResult*</c> family into the client-facing
/// <c>botInlineResult*</c> family, and the matching <c>inputBotInlineMessage*</c> payloads into
/// <c>botInlineMessage*</c>.
/// </summary>
/// <remarks>
/// The input and output constructors are field-for-field mirrors, except that the input side
/// references media by <c>InputPhoto</c>/<c>InputDocument</c> while the output side carries the
/// resolved <c>Photo</c>/<c>Document</c>. Media resolution is done by the caller, which has the
/// query processor; this helper only reshapes what it is given.
/// </remarks>
public static class InlineResultConverter
{
    internal static async Task<(string Text, TVector<IMessageEntity>? Entities, IReplyMarkup? Markup,
        IMessageMedia? Media, StoredRichMessage? Rich)> ResolveSendAsync(IRequestInput input, long widgetOwnerId,
        IInputBotInlineResult result, Ai.IRichMessageService richMessages, Gifs.IInlineResultMediaResolver resolver,
        MyTelegram.Messenger.Services.Interfaces.IMediaHelper mediaHelper,
        IBotInlineMessage? convertedPreview = null)
    {
        if (result.SendMessage is TInputBotInlineMessageRichMessage rich)
        {
            var preview = convertedPreview is TBotInlineMessageRichMessage { RichMessage: TRichMessage body } ? body : null;
            var stored = preview == null
                ? await richMessages.StoreAsync(input, rich.RichMessage)
                : await richMessages.StoreAsync(input, preview);
            return (string.Empty, null, rich.ReplyMarkup, null, stored);
        }

        if (result.SendMessage is TInputBotInlineMessageWidget or TInputBotInlineMessageWidgetId)
        {
            if (convertedPreview is not TBotInlineMessageWidget widget)
                throw new InvalidOperationException("The stored inline widget result has no converted preview.");
            var source = result.SendMessage;
            var inputMedia = widget.WidgetId is long widgetId
                ? (IInputMedia)new TInputMediaWidgetId { WidgetId = widgetId, ChatData = widget.ChatData }
                : source is TInputBotInlineMessageWidget inlineWidget
                ? new TInputMediaWidget
                {
                    AllowQueries = inlineWidget.AllowQueries,
                    SharedWidget = source is TInputBotInlineMessageWidget { SharedWidget: true },
                    Width = widget.Width,
                    Height = widget.Height,
                    Html = Decompress(widget.Payload),
                    PublicData = widget.PublicData,
                    ChatData = widget.ChatData
                }
                : new TInputMediaWidgetId
                {
                    WidgetId = widget.WidgetId ?? 0,
                    ChatData = widget.ChatData
                };
            var saved = await mediaHelper.SaveMediaAsync(inputMedia, widgetOwnerId);
            if (saved is not TMessageMediaWidget savedWidgetMedia)
                throw new InvalidOperationException("The inline widget media helper returned a different media type.");
            var replyMarkup = source switch
            {
                TInputBotInlineMessageWidget inputWidget => inputWidget.ReplyMarkup,
                TInputBotInlineMessageWidgetId inputWidgetId => inputWidgetId.ReplyMarkup,
                _ => null
            };
            var widgetCaption = source switch
            {
                TInputBotInlineMessageWidget inputWidget => inputWidget.Message,
                TInputBotInlineMessageWidgetId inputWidgetId => inputWidgetId.Message,
                _ => string.Empty
            };
            var entities = source switch
            {
                TInputBotInlineMessageWidget inputWidget => inputWidget.Entities,
                TInputBotInlineMessageWidgetId inputWidgetId => inputWidgetId.Entities,
                _ => null
            };
            return (widgetCaption, entities, replyMarkup, new TMessageMediaWidget
            {
                Width = savedWidgetMedia.Width,
                Height = savedWidgetMedia.Height,
                Payload = savedWidgetMedia.Payload,
                CanQuery = savedWidgetMedia.CanQuery,
                PublicData = savedWidgetMedia.PublicData,
                PublicDataHash = savedWidgetMedia.PublicDataHash,
                ChatData = savedWidgetMedia.ChatData,
                WidgetId = savedWidgetMedia.WidgetId
            }, null);
        }

        var message = ToBotInlineMessage(result.SendMessage);
        var media = await resolver.ResolveSendMediaAsync(input.UserId, result, input.Layer);
        var text = media is TMessageMediaGeo or TMessageMediaGeoLive or TMessageMediaVenue or TMessageMediaContact
            ? string.Empty : GetMessageText(message);
        return (text, GetMessageEntities(message), GetReplyMarkup(message), media, null);
    }

    /// <summary>
    /// Reshapes one bot-supplied result for delivery to the client.
    /// </summary>
    /// <param name="photo">Resolved photo for <c>inputBotInlineResultPhoto</c>, if the caller found one.</param>
    /// <param name="document">Resolved document for <c>inputBotInlineResultDocument</c>, if the caller found one.</param>
    /// <param name="urlSigner">
    /// Signs the URLs of web documents so they can be read back through <c>upload.getWebFile</c>. Without
    /// one — or for a host this server will not fetch from — the media is emitted as
    /// <c>webDocumentNoProxy</c>, which tells the client to fetch the URL itself.
    /// </param>
    public static IBotInlineResult? ToBotInlineResult(
        IInputBotInlineResult input,
        IPhoto? photo = null,
        IDocument? document = null,
        WebFiles.IWebDocumentProxy? urlSigner = null,
        TRichMessage? richMessage = null,
        IBotInlineMessage? widgetMessage = null)
    {
        switch (input)
        {
            case TInputBotInlineResult generic:
                return new TBotInlineResult
                {
                    Id = generic.Id,
                    Type = generic.Type,
                    Title = generic.Title,
                    Description = generic.Description,
                    Url = generic.Url,
                    Thumb = ToWebDocument(generic.Thumb, urlSigner),
                    Content = ToWebDocument(generic.Content, urlSigner),
                    SendMessage = widgetMessage ?? ToBotInlineMessage(generic.SendMessage, richMessage)
                };

            case TInputBotInlineResultPhoto photoResult:
                return new TBotInlineMediaResult
                {
                    Id = photoResult.Id,
                    Type = photoResult.Type,
                    Photo = photo,
                    SendMessage = widgetMessage ?? ToBotInlineMessage(photoResult.SendMessage, richMessage)
                };

            case TInputBotInlineResultDocument documentResult:
                return new TBotInlineMediaResult
                {
                    Id = documentResult.Id,
                    Type = documentResult.Type,
                    Title = documentResult.Title,
                    Description = documentResult.Description,
                    Document = document,
                    SendMessage = widgetMessage ?? ToBotInlineMessage(documentResult.SendMessage, richMessage)
                };

            case TInputBotInlineResultGame gameResult:
                return new TBotInlineResult
                {
                    Id = gameResult.Id,
                    Type = "game",
                    Title = gameResult.ShortName,
                    SendMessage = widgetMessage ?? ToBotInlineMessage(gameResult.SendMessage, richMessage)
                };

            default:
                return null;
        }
    }

    /// <summary>
    /// Reshapes the message a result will turn into once the user picks it.
    /// </summary>
    public static IBotInlineMessage ToBotInlineMessage(IInputBotInlineMessage input, TRichMessage? richMessage = null)
    {
        switch (input)
        {
            case TInputBotInlineMessageRichMessage rich:
                return new TBotInlineMessageRichMessage
                {
                    RichMessage = richMessage ?? throw Ai.RichMarkup.Invalid(),
                    ReplyMarkup = rich.ReplyMarkup
                };
            case TInputBotInlineMessageText text:
                return new TBotInlineMessageText
                {
                    NoWebpage = text.NoWebpage,
                    InvertMedia = text.InvertMedia,
                    Message = text.Message,
                    Entities = text.Entities,
                    ReplyMarkup = text.ReplyMarkup
                };

            case TInputBotInlineMessageWidget or TInputBotInlineMessageWidgetId:
                throw new InvalidOperationException("Inline widgets require media conversion before serialization.");

            case TInputBotInlineMessageMediaAuto auto:
                return new TBotInlineMessageMediaAuto
                {
                    InvertMedia = auto.InvertMedia,
                    Message = auto.Message,
                    Entities = auto.Entities,
                    ReplyMarkup = auto.ReplyMarkup
                };

            case TInputBotInlineMessageMediaGeo geo:
                return new TBotInlineMessageMediaGeo
                {
                    Geo = ToGeoPoint(geo.GeoPoint),
                    Heading = geo.Heading,
                    Period = geo.Period,
                    ProximityNotificationRadius = geo.ProximityNotificationRadius,
                    ReplyMarkup = geo.ReplyMarkup
                };

            case TInputBotInlineMessageMediaVenue venue:
                return new TBotInlineMessageMediaVenue
                {
                    Geo = ToGeoPoint(venue.GeoPoint),
                    Title = venue.Title,
                    Address = venue.Address,
                    Provider = venue.Provider,
                    VenueId = venue.VenueId,
                    VenueType = venue.VenueType,
                    ReplyMarkup = venue.ReplyMarkup
                };

            case TInputBotInlineMessageMediaContact contact:
                return new TBotInlineMessageMediaContact
                {
                    PhoneNumber = contact.PhoneNumber,
                    FirstName = contact.FirstName,
                    LastName = contact.LastName,
                    Vcard = contact.Vcard,
                    ReplyMarkup = contact.ReplyMarkup
                };

            case TInputBotInlineMessageGame game:
                // A game message carries no text of its own; the client renders the game itself.
                return new TBotInlineMessageMediaAuto
                {
                    Message = string.Empty,
                    ReplyMarkup = game.ReplyMarkup
                };

            default:
                return new TBotInlineMessageText { Message = string.Empty };
        }
    }

    private static string Decompress(ReadOnlyMemory<byte> payload)
    {
        using var input = new MemoryStream(payload.ToArray());
        using var zlib = new System.IO.Compression.ZLibStream(input, System.IO.Compression.CompressionMode.Decompress);
        using var reader = new StreamReader(zlib, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Extracts the plain text a result should post, used when actually sending the message.
    /// </summary>
    public static string GetMessageText(IBotInlineMessage message)
    {
        return message switch
        {
            TBotInlineMessageText text => text.Message,
            TBotInlineMessageMediaAuto auto => auto.Message,
            TBotInlineMessageMediaVenue venue => $"{venue.Title}\n{venue.Address}",
            TBotInlineMessageMediaContact contact =>
                $"{contact.FirstName} {contact.LastName}".Trim() + $"\n{contact.PhoneNumber}",
            _ => string.Empty
        };
    }

    /// <summary>
    /// Extracts the entities attached to a result's message, if any.
    /// </summary>
    public static TVector<IMessageEntity>? GetMessageEntities(IBotInlineMessage message)
    {
        return message switch
        {
            TBotInlineMessageText text => text.Entities,
            TBotInlineMessageMediaAuto auto => auto.Entities,
            _ => null
        };
    }

    /// <summary>
    /// Extracts the inline keyboard attached to a result's message, if any.
    /// </summary>
    public static IReplyMarkup? GetReplyMarkup(IBotInlineMessage message)
    {
        return message switch
        {
            TBotInlineMessageRichMessage rich => rich.ReplyMarkup,
            TBotInlineMessageText text => text.ReplyMarkup,
            TBotInlineMessageMediaAuto auto => auto.ReplyMarkup,
            TBotInlineMessageMediaGeo geo => geo.ReplyMarkup,
            TBotInlineMessageMediaVenue venue => venue.ReplyMarkup,
            TBotInlineMessageMediaContact contact => contact.ReplyMarkup,
            _ => null
        };
    }

    private static IWebDocument? ToWebDocument(IInputWebDocument? input,
        WebFiles.IWebDocumentProxy? urlSigner)
    {
        if (input is not TInputWebDocument document)
        {
            return null;
        }

        // Proxied whenever this server can serve the body: Telegram clients only render inline media
        // that is a `webDocument` — Android's ContextLinkCell tests `instanceof TL_webDocument`, and
        // `webDocumentNoProxy` is a sibling class, so a no-proxy result leaves an empty tile. The access
        // hash is the signature that lets the URL back in through upload.getWebFile.
        if (urlSigner != null && urlSigner.CanProxy(document.Url))
        {
            return new TWebDocument
            {
                Url = document.Url,
                AccessHash = urlSigner.Sign(document.Url),
                Size = document.Size,
                MimeType = document.MimeType,
                Attributes = document.Attributes
            };
        }

        return new TWebDocumentNoProxy
        {
            Url = document.Url,
            Size = document.Size,
            MimeType = document.MimeType,
            Attributes = document.Attributes
        };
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
}
