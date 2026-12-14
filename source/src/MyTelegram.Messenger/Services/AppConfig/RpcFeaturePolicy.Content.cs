using Ephemeral = MyTelegram.Schema.Ephemeral;
using StoryApi = MyTelegram.Schema.Stories;

namespace MyTelegram.Messenger.Services.AppConfig;

public sealed partial class RpcFeaturePolicy
{
    private async ValueTask CheckStoryAsync(IRequestInput input, IObject request)
    {
        var entities = request switch
        {
            StoryApi.RequestSendStory send => send.Entities,
            StoryApi.RequestEditStory edit => edit.Entities,
            StoryApi.RequestStartLive live => live.Entities,
            _ => null
        };
        if (entities?.Any(MessageEntityKinds.IsManual) == true)
            await RequireModeAsync(input, "stories_entities", Disabled);

        var areas = request switch
        {
            StoryApi.RequestSendStory send => send.MediaAreas,
            StoryApi.RequestEditStory edit => edit.MediaAreas,
            _ => null
        };
        if (areas == null) return;
        if (areas.OfType<TMediaAreaUrl>().Count() > config.GetInt32Value("stories_area_url_max", 0))
            Disabled.ThrowRpcError();
        var reactions = areas.OfType<TMediaAreaSuggestedReaction>().Count();
        if (reactions == 0) return;
        var caller = await users.GetAsync((long?)input.UserId);
        var key = caller?.Premium == true ? "stories_suggested_reactions_limit_premium" : "stories_suggested_reactions_limit_default";
        if (reactions > config.GetInt32Value(key, 0)) RpcErrors.RpcErrors400.ReactionInvalid.ThrowRpcError();
    }

    // Returns whether the operation publishes rich content. Drafts and previews do not publish.
    private bool CheckContent(IObject request)
    {
        switch (request)
        {
            case Schema.Photos.RequestUploadProfilePhoto { VideoEmojiMarkup: not null }
                or Schema.Photos.RequestUploadContactProfilePhoto { VideoEmojiMarkup: not null }
                or RequestEditChatPhoto { Photo: TInputChatUploadedPhoto { VideoEmojiMarkup: not null } }
                or Schema.Channels.RequestEditPhoto { Photo: TInputChatUploadedPhoto { VideoEmojiMarkup: not null } }:
                Require("upload_markup_video");
                break;
            case RequestSendMessage send: return send.RichMessage != null;
            case RequestEditMessage edit: CheckMedia(edit.Media); return edit.RichMessage != null;
            case RequestEditInlineBotMessage edit: CheckMedia(edit.Media); return edit.RichMessage != null;
            case Ephemeral.RequestSendMessage send: CheckMedia(send.Media); return send.RichMessage != null;
            case Ephemeral.RequestEditMessage edit: CheckMedia(edit.Media); return edit.RichMessage != null;
            case RequestSendMedia send: CheckMedia(send.Media); break;
            case RequestUploadMedia upload: CheckMedia(upload.Media); break;
            case RequestUploadImportedMedia upload: CheckMedia(upload.Media); break;
            case RequestSaveDraft draft: CheckMedia(draft.Media); break;
            case StoryApi.RequestSendStory send: CheckMedia(send.Media); break;
            case StoryApi.RequestEditStory edit: CheckMedia(edit.Media); break;
            case Schema.Bots.RequestAddPreviewMedia add: CheckMedia(add.Media); break;
            case Schema.Bots.RequestEditPreviewMedia edit: CheckMedia(edit.NewMedia); break;
            case Schema.Payments.RequestExportInvoice export: CheckMedia(export.InvoiceMedia); break;
            case RequestSendMultiMedia { MultiMedia: { } items }:
                foreach (var item in items) CheckMedia(item.Media);
                break;
            case RequestSetInlineBotResults { Results: { } results }:
                var rich = false;
                foreach (var result in results) rich |= CheckInline(result);
                return rich;
            case RequestSavePreparedInlineMessage save: return CheckInline(save.Result);
            case RequestSendWebViewResultMessage send: return CheckInline(send.Result);
            case RequestSetBotGuestChatResult guest: return CheckInline(guest.Result);
        }
        return false;
    }

    private bool CheckInline(IInputBotInlineResult result)
    {
        if (result?.SendMessage is TInputBotInlineMessageWidget or TInputBotInlineMessageWidgetId) RequireWidgets();
        return result?.SendMessage is TInputBotInlineMessageRichMessage;
    }

    private void RequireWidgets()
    {
        // The two switches target different clients. Only a joint shutdown closes the shared RPC.
        if (config.GetBoolValue("widgets_disabled", true) && config.GetBoolValue("web_widgets_disabled", true))
            Disabled.ThrowRpcError();
    }

    private void CheckMedia(IInputMedia? media)
    {
        switch (media)
        {
            case TInputMediaWidget or TInputMediaWidgetId: RequireWidgets(); break;
            case TInputMediaInvoice invoice: CheckMedia(invoice.ExtendedMedia); break;
            case TInputMediaPaidMedia paid:
                if (paid.StarsAmount <= 0 || paid.StarsAmount > config.GetInt64Value("stars_paid_post_amount_max", 0))
                    RpcErrors.RpcErrors400.ExtendedMediaAmountInvalid.ThrowRpcError();
                if (paid.ExtendedMedia != null)
                    foreach (var item in paid.ExtendedMedia) CheckMedia(item);
                break;
            case TInputMediaStakeDice dice:
                var minimum = config.GetInt64Value("ton_stakedice_stake_amount_min", 0);
                if (minimum <= 0 || dice.TonAmount < minimum ||
                    dice.TonAmount > config.GetInt64Value("ton_stakedice_stake_amount_max", 0))
                    Disabled.ThrowRpcError();
                break;
            case TInputMediaPoll poll:
                if (poll.Poll is TPoll p)
                {
                    if (p.CountriesIso2?.Count > config.GetInt32Value("poll_countries_max", 0)) Disabled.ThrowRpcError();
                    if (p.Answers != null)
                        foreach (var answer in p.Answers.OfType<TInputPollAnswer>()) CheckMedia(answer.Media);
                }
                CheckMedia(poll.AttachedMedia);
                CheckMedia(poll.SolutionMedia);
                break;
        }
    }
}
