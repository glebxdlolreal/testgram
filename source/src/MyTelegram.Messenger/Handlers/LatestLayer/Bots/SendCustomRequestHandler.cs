using System.Text.Json;
using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// Sends a custom request; for bots only
/// Possible errors
/// Code Type Description
/// 400 DATA_JSON_INVALID The provided JSON data is invalid.
/// 400 METHOD_INVALID The specified method is invalid.
/// 400 USER_BOT_REQUIRED This method can only be called by a bot.
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.sendCustomRequest"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✖] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class SendCustomRequestHandler(
    IQueryProcessor queryProcessor,
    IBotCustomRequestRouter customRequestRouter)
    : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestSendCustomRequest, MyTelegram.Schema.IDataJSON>
{
    protected override async Task<MyTelegram.Schema.IDataJSON> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Bots.RequestSendCustomRequest obj)
    {
        var userReadModel = await queryProcessor.ProcessAsync(new GetUserByIdQuery(input.UserId));
        if (userReadModel == null || !userReadModel.Bot || userReadModel.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.UserBotRequired.ThrowRpcError();
        }

        if (string.IsNullOrWhiteSpace(obj.CustomMethod))
        {
            RpcErrors.RpcErrors400.MethodInvalid.ThrowRpcError();
        }

        var rawParams = obj.Params?.Data;
        if (string.IsNullOrWhiteSpace(rawParams))
        {
            RpcErrors.RpcErrors400.DataJsonInvalid.ThrowRpcError();
        }

        JsonDocument parsedParams;
        try
        {
            parsedParams = JsonDocument.Parse(rawParams!);
        }
        catch (JsonException)
        {
            RpcErrors.RpcErrors400.DataJsonInvalid.ThrowRpcError();
            return null!;
        }

        using (parsedParams)
        {
            if (parsedParams.RootElement.ValueKind != JsonValueKind.Object)
            {
                RpcErrors.RpcErrors400.DataJsonInvalid.ThrowRpcError();
            }

            var resultJson = await customRequestRouter.ExecuteAsync(
                input,
                userReadModel!,
                obj.CustomMethod,
                parsedParams.RootElement);

            return new TDataJSON { Data = resultJson };
        }
    }
}
