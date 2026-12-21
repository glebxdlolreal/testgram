using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// Prepare a peer request button for a <a href="https://corefork.telegram.org/api/bots/webapps">Mini App</a>
/// (<a href="https://corefork.telegram.org/api/web-events#web-app-request-chat">web_app_request_chat</a>).
/// Possible errors
/// Code Type Description
/// 400 BUTTON_INVALID The specified button is invalid.
/// 400 USER_BOT_REQUIRED This method can only be called by a bot.
/// 400 USER_ID_INVALID The provided user ID is invalid.
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.requestWebViewButton"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✖] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class RequestWebViewButtonHandler(
    IQueryProcessor queryProcessor,
    IAccessHashHelper2 hashes,
    IBotRequestedButtonStore requestedButtonStore)
    : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestRequestWebViewButton, MyTelegram.Schema.Bots.IRequestedButton>
{
    public const int MaxQuantityLimit = 10;

    protected override async Task<MyTelegram.Schema.Bots.IRequestedButton> HandleCoreAsync(
        IRequestInput input, MyTelegram.Schema.Bots.RequestRequestWebViewButton obj)
    {
        var botReadModel = await queryProcessor.ProcessAsync(new GetUserByIdQuery(input.UserId));
        if (botReadModel == null || !botReadModel.Bot)
        {
            RpcErrors.RpcErrors400.UserBotRequired.ThrowRpcError();
        }

        if (obj.UserId is not TInputUser inputUser)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
            return null!;
        }

        await hashes.CheckAccessHashAsync(input, inputUser);
        var targetUser = await queryProcessor.ProcessAsync(new GetUserByIdQuery(inputUser.UserId));
        if (targetUser == null || targetUser.IsDeleted == true || targetUser.Bot)
        {
            RpcErrors.RpcErrors400.UserIdInvalid.ThrowRpcError();
        }

        var requestPeerButton = ValidateAndNormalizeButton(obj.Button);
        var reqId = await requestedButtonStore.CreateAsync(input.UserId, inputUser.UserId, requestPeerButton);

        return new MyTelegram.Schema.Bots.TRequestedButton
        {
            WebappReqId = reqId
        };
    }

    internal static TKeyboardButton ValidateAndNormalizeButton(IKeyboardButton? button)
    {
        if (button is not TKeyboardButton kb)
        {
            RpcErrors.RpcErrors400.ButtonInvalid.ThrowRpcError();
            return null!;
        }

        TInputButtonTypeRequestPeer? normalized = kb.Type switch
        {
            TInputButtonTypeRequestPeer inputType => inputType,
            TButtonTypeRequestPeer reqType => new TInputButtonTypeRequestPeer
            {
                ButtonId = reqType.ButtonId,
                PeerType = reqType.PeerType,
                MaxQuantity = reqType.MaxQuantity
            },
            _ => null
        };

        if (normalized == null || normalized.PeerType == null)
        {
            RpcErrors.RpcErrors400.ButtonInvalid.ThrowRpcError();
            return null!;
        }

        var maxQty = normalized.MaxQuantity;
        if (maxQty < 1 || maxQty > MaxQuantityLimit)
        {
            RpcErrors.RpcErrors400.ButtonInvalid.ThrowRpcError();
        }

        // Non-user peer types only support selecting 1 peer (TDLib MessageContent.cpp:11652).
        if (normalized.PeerType is not TRequestPeerTypeUser && maxQty > 1)
        {
            RpcErrors.RpcErrors400.ButtonInvalid.ThrowRpcError();
        }

        // Per corefork api/bots/buttons#requesting-a-managed-bot, do not allow
        // name_requested / username_requested / photo_requested on requestPeerTypeCreateBot.
        if (normalized.PeerType is TRequestPeerTypeCreateBot create &&
            (!create.BotManaged || normalized.NameRequested || normalized.UsernameRequested || normalized.PhotoRequested))
        {
            RpcErrors.RpcErrors400.ButtonInvalid.ThrowRpcError();
        }

        return new TKeyboardButton
        {
            Text = kb.Text,
            Style = kb.Style,
            Type = normalized
        };
    }
}
