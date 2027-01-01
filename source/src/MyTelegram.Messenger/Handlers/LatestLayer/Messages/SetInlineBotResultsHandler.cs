using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Messenger.Services.Impl;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Messages;
/// <summary>
/// Answer an inline query, for bots only
/// Possible errors
/// Code Type Description
/// 400 NEXT_OFFSET_INVALID The specified offset is longer than 64 bytes.
/// 400 QUERY_ID_INVALID The query ID is invalid.
/// 400 RESULTS_TOO_MUCH Too many results were provided.
/// 400 RESULT_ID_DUPLICATE You provided a duplicate result ID.
/// 400 SWITCH_PM_TEXT_EMPTY The switch_pm.text field was empty.
/// 400 SWITCH_WEBVIEW_URL_INVALID The URL specified in switch_webview.url is invalid!
/// 400 USER_BOT_REQUIRED This method can only be called by a bot.
/// <para><c>See <a href="https://corefork.telegram.org/method/messages.setInlineBotResults"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✖] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class SetInlineBotResultsHandler(
    IMongoDatabase mongoDatabase,
    IQueryProcessor queryProcessor,
    MyTelegram.Messenger.Services.Gifs.IInlineResultMediaResolver mediaResolver,
    MyTelegram.Messenger.Services.WebFiles.IWebDocumentProxy webDocumentProxy,
    MyTelegram.Messenger.Services.Interfaces.IMediaHelper mediaHelper,
    Services.Ai.IRichMessageService richMessages,
    ILogger<SetInlineBotResultsHandler> logger) : RpcResultObjectHandler<MyTelegram.Schema.Messages.RequestSetInlineBotResults, IBool>
{
    private const string PendingCollection = "pending_inline_queries";
    private const string ResultsCollection = "inline_bot_results";

    /// <summary>Upstream caps a single answer at 50 results.</summary>
    private const int MaxResults = 50;

    /// <summary>next_offset is limited to 64 bytes by the API.</summary>
    private const int MaxNextOffsetLength = 64;

    /// <summary>How long a stored answer stays available for messages.sendInlineBotResult.</summary>
    private static readonly TimeSpan ResultsRetention = TimeSpan.FromHours(1);

    protected override async Task<IBool> HandleCoreAsync(IRequestInput input, MyTelegram.Schema.Messages.RequestSetInlineBotResults obj)
    {
        var botReadModel = await queryProcessor.ProcessAsync(new GetUserByIdQuery(input.UserId));
        if (botReadModel == null || !botReadModel.Bot)
        {
            RpcErrors.RpcErrors400.UserBotRequired.ThrowRpcError();
        }

        if (obj.Results.Count > MaxResults)
        {
            RpcErrors.RpcErrors400.ResultsTooMuch.ThrowRpcError();
        }

        if (obj.NextOffset != null && Encoding.UTF8.GetByteCount(obj.NextOffset) > MaxNextOffsetLength)
        {
            RpcErrors.RpcErrors400.NextOffsetInvalid.ThrowRpcError();
        }

        if (obj.SwitchPm is TInlineBotSwitchPM switchPm && string.IsNullOrEmpty(switchPm.Text))
        {
            RpcErrors.RpcErrors400.SwitchPmTextEmpty.ThrowRpcError();
        }

        if (obj.SwitchWebview is TInlineBotWebView switchWebview &&
            !Uri.TryCreate(switchWebview.Url, UriKind.Absolute, out _))
        {
            RpcErrors.RpcErrors400.SwitchWebviewUrlInvalid.ThrowRpcError();
        }

        ValidateResultEntities(obj.Results);

        var pendingCollection = mongoDatabase.GetCollection<BsonDocument>(PendingCollection);
        var pendingFilter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("query_id", obj.QueryId),
            Builders<BsonDocument>.Filter.Eq("bot_id", input.UserId));

        var pending = await pendingCollection.Find(pendingFilter).FirstOrDefaultAsync();
        if (pending == null)
        {
            // The user already timed out, or this query id was never issued to this bot.
            logger.LogWarning("Inline query not found: queryId={QueryId} botId={BotId}", obj.QueryId, input.UserId);
            RpcErrors.RpcErrors400.QueryIdInvalid.ThrowRpcError();
        }

        var converted = await ConvertResultsAsync(obj.Results, input);

        await mongoDatabase.GetCollection<BsonDocument>(ResultsCollection).ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", $"inline-results-{obj.QueryId}"),
            new BsonDocument
            {
                ["_id"] = $"inline-results-{obj.QueryId}",
                ["query_id"] = obj.QueryId,
                ["bot_id"] = input.UserId,
                ["user_id"] = pending!.TryGetValue("user_id", out var userIdValue) ? userIdValue : BsonNull.Value,
                ["query"] = pending.TryGetValue("query", out var queryValue) ? queryValue : string.Empty,
                ["gallery"] = obj.Gallery,
                ["private"] = obj.Private,
                ["cache_time"] = obj.CacheTime,
                ["next_offset"] = obj.NextOffset ?? string.Empty,
                ["switch_pm"] = obj.SwitchPm?.ToBytes() ?? Array.Empty<byte>(),
                ["switch_webview"] = obj.SwitchWebview?.ToBytes() ?? Array.Empty<byte>(),
                ["results"] = converted.ToBytes(),
                // Raw input results are kept so sendInlineBotResult can rebuild the outgoing message.
                ["input_results"] = obj.Results.ToBytes(),
                ["expires_at"] = DateTime.UtcNow.Add(ResultsRetention).ToTimestamp()
            },
            new ReplaceOptions { IsUpsert = true });

        await pendingCollection.UpdateOneAsync(pendingFilter, Builders<BsonDocument>.Update
            .Set("success", true)
            .Set("error", string.Empty)
            .Set("responded_at", DateTime.UtcNow.ToTimestamp()));

        return new TBoolTrue();
    }

    /// <summary>
    /// A result's <c>send_message</c> carries styled text, and the bot only learns that its offsets
    /// are wrong when a user picks the result. Rejecting the answer here reports the mistake to the
    /// bot instead. See https://corefork.telegram.org/api/entities
    /// </summary>
    private static void ValidateResultEntities(TVector<IInputBotInlineResult> results)
    {
        foreach (var result in results)
        {
            switch (result.SendMessage)
            {
                case TInputBotInlineMessageText text:
                    MessageEntityValidator.Validate(text.Message, text.Entities);
                    break;
                case TInputBotInlineMessageMediaAuto auto:
                    MessageEntityValidator.Validate(auto.Message, auto.Entities);
                    break;
                case TInputBotInlineMessageWidget widget:
                    MessageEntityValidator.Validate(widget.Message, widget.Entities);
                    break;
                case TInputBotInlineMessageWidgetId widgetId:
                    MessageEntityValidator.Validate(widgetId.Message, widgetId.Entities);
                    break;
            }
        }
    }

    /// <summary>
    /// Maps the bot's input results to their client-facing shape. Results whose type is not
    /// recognised are dropped rather than aborting the whole answer.
    ///
    /// <para>The media a result references is resolved here. Without it a
    /// <c>botInlineMediaResult</c> reaches the client with neither photo nor document — the flag is
    /// only set when the field is non-null — so a media result had nothing to render.</para>
    /// </summary>
    private async Task<TVector<IBotInlineResult>> ConvertResultsAsync(TVector<IInputBotInlineResult> results, IRequestInput input)
    {
        var converted = new TVector<IBotInlineResult>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var result in results)
        {
            var rich = result.SendMessage is TInputBotInlineMessageRichMessage message
                ? await richMessages.ResolveAsync(input, message.RichMessage) : null;
            var document = await mediaResolver.ResolveDocumentAsync(result);
            var photo = await mediaResolver.ResolvePhotoAsync(result, input.Layer);
            IBotInlineMessage? widgetMessage = null;
            switch (result.SendMessage)
            {
                case TInputBotInlineMessageWidget widget:
                {
                    try
                    {
                        widgetMessage = ToInlineWidget(widget, MediaHelper.CreateWidgetPreview(new TInputMediaWidget
                        {
                            AllowQueries = widget.AllowQueries,
                            SharedWidget = widget.SharedWidget,
                            Width = widget.Width,
                            Height = widget.Height,
                            Html = widget.Html,
                            PublicData = widget.PublicData,
                            ChatData = widget.ChatData
                        }));
                    }
                    catch (RpcException)
                    {
                        continue;
                    }
                    break;
                }
                case TInputBotInlineMessageWidgetId widgetId:
                {
                    var media = await mediaHelper.SaveMediaAsync(new TInputMediaWidgetId
                    {
                        WidgetId = widgetId.WidgetId,
                        ChatData = widgetId.ChatData
                    }, input.UserId);
                    widgetMessage = ToInlineWidget(widgetId, media as TMessageMediaWidget);
                    break;
                }
            }
            var botInlineResult = InlineResultConverter.ToBotInlineResult(result, photo: photo, document: document,
                urlSigner: webDocumentProxy, richMessage: rich, widgetMessage: widgetMessage);
            if (botInlineResult == null)
            {
                continue;
            }

            if (string.IsNullOrEmpty(result.Id) || result.Id.Length > 64)
                RpcErrors.RpcErrors400.ResultIdInvalid.ThrowRpcError();

            if (!seenIds.Add(result.Id))
            {
                RpcErrors.RpcErrors400.ResultIdDuplicate.ThrowRpcError();
            }

            converted.Add(botInlineResult);
        }

        return converted;
    }

    private static TBotInlineMessageWidget ToInlineWidget(IInputBotInlineMessage source, TMessageMediaWidget media)
    {
        return new TBotInlineMessageWidget
        {
            InvertMedia = source switch
            {
                TInputBotInlineMessageWidget widget => widget.InvertMedia,
                TInputBotInlineMessageWidgetId widgetId => widgetId.InvertMedia,
                _ => false
            },
            Width = media.Width,
            Height = media.Height,
            Payload = media.Payload,
            PublicData = media.PublicData,
            PublicDataHash = media.PublicDataHash,
            ChatData = media.ChatData,
            ReplyMarkup = source switch
            {
                TInputBotInlineMessageWidget widget => widget.ReplyMarkup,
                TInputBotInlineMessageWidgetId widgetId => widgetId.ReplyMarkup,
                _ => null
            },
            WidgetId = media.WidgetId,
            Message = source switch
            {
                TInputBotInlineMessageWidget widget => widget.Message,
                TInputBotInlineMessageWidgetId widgetId => widgetId.Message,
                _ => string.Empty
            },
            Entities = source switch
            {
                TInputBotInlineMessageWidget widget => widget.Entities,
                TInputBotInlineMessageWidgetId widgetId => widgetId.Entities,
                _ => null
            }
        };
    }
}
