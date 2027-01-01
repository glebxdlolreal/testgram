using MyTelegram.Messenger.Services.Ai;
using MyTelegram.Messenger.Services.Payments;
using MyTelegram.Messenger.Services.Premium;
using BotsApi = MyTelegram.Schema.Bots;
using CommunitiesApi = MyTelegram.Schema.Communities;
using Ephemeral = MyTelegram.Schema.Ephemeral;
using FeedApi = MyTelegram.Schema.Feed;
using PaymentsApi = MyTelegram.Schema.Payments;
using StoriesApi = MyTelegram.Schema.Stories;
using Wallet = MyTelegram.Schema.Wallet;

namespace MyTelegram.Messenger.Services.AppConfig;

/// <summary>Runs on each decoded request at execution, including converted and deferred requests.</summary>
public sealed partial class RpcFeaturePolicy(IAppConfigHelper config, IUserAppService users,
    IPremiumPurchaseGate premium, IStarsPurchaseGate stars) : IRpcFeaturePolicy
{
    private static readonly RpcError Disabled = AiTextService.FeatureDisabledError;

    public async ValueTask CheckAsync(IRequestInput input, IObject request)
    {
        var ns = request.GetType().Namespace;
        if (ns == typeof(FeedApi.RequestGetFeed).Namespace || request is RequestEditChannelNews or RequestReportFeedEvents)
            await RequireModeAsync(input, "news_feed", Disabled);

        if (ns == typeof(Wallet.RequestGetState).Namespace || ns == typeof(Schema.Toncenter.RequestGetStreamingUrl).Namespace || request is PaymentsApi.RequestWithdrawStarsRevenueToWallet)
        {
            Require(Services.Wallets.WalletNetwork.IsMainnet ? Services.Wallets.WalletNetwork.Feature : "wallet_available");
            if (input.UserId <= 0 || input.UserId is >= MyTelegramConsts.BotUserInitId and <= MyTelegramConsts.ChatIdInitId)
                Disabled.ThrowRpcError();
            if (request is Wallet.RequestGetStakingInfo or Wallet.RequestStake or Wallet.RequestUnstake)
                Require("wallet_staking");
            if (request is Wallet.RequestGetGaslessInfo or Wallet.RequestSendTransfer { DataGasless: not null })
                RequireCapacity("wallet_gasless_daily_transfers");
        }

        if (ns == typeof(PaymentsApi.RequestGetPaymentForm).Namespace)
            await CheckPaymentAsync(input, request);

        switch (request)
        {
            case CommunitiesApi.RequestCreate create:
                CheckLink(create.Peer);
                break;
            case CommunitiesApi.RequestTogglePeerLink { Deleted: false } link:
                CheckLink(link.Peer);
                break;
            case CommunitiesApi.RequestTogglePeerLinkRequestApproval { Reject: false } approval:
                CheckLink(approval.Peer);
                break;
            case CommunitiesApi.RequestToggleAllPeerLinkRequestApproval { Reject: false }:
                if (config.GetInt32Value("community_bot_peers_limit", 0) <= 0)
                    RequireCapacity("community_peers_limit");
                break;
            case RequestInviteUsersToBot:
                Require("bot_invites_enabled");
                break;
            case BotsApi.RequestAddUsername or BotsApi.RequestCheckUsername { Additional: true }:
                RequireCapacity("bot_additional_usernames_limit");
                break;
            case BotsApi.RequestUpdateStarRefProgram:
                Require("starref_program_allowed", RpcErrors.RpcErrors400.BotInvalid);
                break;
            case RequestGetWidgetPublicData or RequestEditWidgetData or RequestEditMessageWidgetData
                or RequestEditInlineBotMessageWidgetData or RequestGetBotWidgetQueryAnswer or RequestSetBotWidgetQueryAnswer
                or BotsApi.RequestGetProfileWidgetPublicData or BotsApi.RequestGetProfileWidgetQueryAnswer
                or BotsApi.RequestEditProfileWidgetData or BotsApi.RequestEditProfileWidgetChatData:
                RequireWidgets();
                break;
            case RequestToggleAutotranslation { Enabled: true } or RequestTogglePeerTranslations { Disabled: false }
                or FeedApi.RequestSetForYouSettings { TranslateToLang.Length: > 0 }:
                await RequireModeAsync(input, "translations_auto_enabled", RpcErrors.RpcErrors406.TranslationsDisabled);
                break;
            case RequestTranslateText or RequestTranslateRichMessage or FeedApi.RequestTranslatePosts
                or RequestComposeMessageWithAI { TranslateToLang: not null }
                or RequestComposeRichMessageWithAI { TranslateToLang: not null }:
                await RequireModeAsync(input, "translations_manual_enabled", RpcErrors.RpcErrors406.TranslationsDisabled);
                break;
            case RequestSummarizeText:
                Require("summarize_enabled");
                break;
            case RequestSetGlobalPrivacySettings { Settings: { } settings }:
                if (settings.ArchiveAndMuteNewNoncontactPeers)
                    Require("autoarchive_setting_available", RpcErrors.RpcErrors400.AutoarchiveNotAvailable);
                if (settings.NewNoncontactPeersRequirePremium &&
                    !config.GetBoolValue("new_noncontact_peers_require_premium_without_ownpremium", false))
                {
                    await RequirePremiumAsync(input, forbidden: true);
                }
                config.EnsurePaidMessageAllowed(settings.NoncontactPeersPaidStars);
                break;
            case RequestUpdatePaidMessagesPrice price:
                config.EnsurePaidMessageAllowed(price.SendPaidMessagesStars);
                break;
            case RequestSendPaidReaction reaction:
                Require("stars_paid_reactions_available", RpcErrors.RpcErrors400.ReactionsCountInvalid);
                if (reaction.Count > config.GetInt32Value("stars_paid_reaction_amount_max", 0))
                    RpcErrors.RpcErrors400.ReactionsCountInvalid.ThrowRpcError();
                break;
            case RequestSetChatAvailableReactions { PaidEnabled: true }:
                Require("stars_paid_reactions_available", RpcErrors.RpcErrors400.ReactionsTooMany);
                break;
            case RequestGetPaidReactionPrivacy or RequestTogglePaidReactionPrivacy:
                Require("stars_paid_reactions_available");
                break;
            case StoriesApi.RequestCanSendStory or StoriesApi.RequestSendStory or StoriesApi.RequestStartLive or StoriesApi.RequestEditStory:
                await RequireModeAsync(input, "stories_posting", new RpcError(400, "STORIES_DISABLED"));
                await CheckStoryAsync(input, request);
                break;
            case RequestInitPasskeyRegistration or RequestRegisterPasskey:
                if (config.GetInt32Value("passkeys_account_passkeys_max", 0) <= 0)
                    new RpcError(400, "PASSKEYS_TOO_MUCH").ThrowRpcError();
                break;
        }

        if (request is Ephemeral.RequestSendMessage { Welcome: true } or Ephemeral.RequestEditMessage { Welcome: true }
            or Ephemeral.RequestGetWelcomeMessages)
            RequireCapacity("ephemeral_welcome_messages_max");

        if (CheckContent(request))
            await RequireModeAsync(input, "rich_message_posting", RpcErrors.RpcErrors403.ChatWriteForbidden);
    }

    private void CheckLink(IInputPeer peer) => RequireCapacity(peer is TInputPeerUser or TInputPeerUserFromMessage
        ? "community_bot_peers_limit" : "community_peers_limit");

    private void RequireCapacity(string key)
    {
        if (config.GetInt32Value(key, 0) <= 0) Disabled.ThrowRpcError();
    }

    private void Require(string key, RpcError? error = null)
    {
        if (!config.GetBoolValue(key, false)) (error ?? Disabled).ThrowRpcError();
    }

    private void RequireUnblocked(string key, RpcError? error = null)
    {
        if (config.GetBoolValue(key, true)) (error ?? Disabled).ThrowRpcError();
    }

    private async ValueTask RequirePremiumAsync(IRequestInput input, bool forbidden)
    {
        try
        {
            await users.CheckAccountPremiumStatusAsync(input.UserId);
        }
        catch (RpcException ex) when (forbidden && ex.Message == "PREMIUM_ACCOUNT_REQUIRED")
        {
            RpcErrors.RpcErrors403.PremiumAccountRequired.ThrowRpcError();
        }
    }

    private async ValueTask RequireModeAsync(IRequestInput input, string key, RpcError error)
    {
        switch (config.GetStringValue(key, "disabled"))
        {
            case "enabled": return;
            case "premium":
                await RequirePremiumAsync(input, forbidden: key is "rich_message_posting" or "stories_posting");
                return;
            default: error.ThrowRpcError(); break;
        }
    }
}
