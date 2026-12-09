using System.Text.Json;
using MyTelegram.Messenger.Services.Bots;

namespace MyTelegram.Messenger.Handlers.LatestLayer.Bots;

/// <summary>
/// Answers a custom query; for bots only
/// Possible errors
/// Code Type Description
/// 400 DATA_JSON_INVALID The provided JSON data is invalid.
/// 400 QUERY_ID_INVALID The query ID is invalid.
/// 400 USER_BOT_REQUIRED This method can only be called by a bot.
/// <para><c>See <a href="https://corefork.telegram.org/method/bots.answerWebhookJSONQuery"/> </c></para>
/// </summary>
/// <remarks>
/// Access: [User ✖] [Bot ✔] [Anonymous ✖]
/// </remarks>
internal sealed class AnswerWebhookJSONQueryHandler(
    IQueryProcessor queryProcessor,
    IWebhookJsonQueryStore webhookJsonQueryStore)
    : RpcResultObjectHandler<MyTelegram.Schema.Bots.RequestAnswerWebhookJSONQuery, IBool>
{
    protected override async Task<IBool> HandleCoreAsync(
        IRequestInput input,
        MyTelegram.Schema.Bots.RequestAnswerWebhookJSONQuery obj)
    {
        var userReadModel = await queryProcessor.ProcessAsync(new GetUserByIdQuery(input.UserId));
        if (userReadModel == null || !userReadModel.Bot || userReadModel.IsDeleted == true)
        {
            RpcErrors.RpcErrors400.UserBotRequired.ThrowRpcError();
        }

        if (obj.QueryId <= 0)
        {
            RpcErrors.RpcErrors400.QueryIdInvalid.ThrowRpcError();
        }

        var rawJson = obj.Data?.Data;
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            RpcErrors.RpcErrors400.DataJsonInvalid.ThrowRpcError();
        }

        try
        {
            using var _ = JsonDocument.Parse(rawJson!);
        }
        catch (JsonException)
        {
            RpcErrors.RpcErrors400.DataJsonInvalid.ThrowRpcError();
        }

        var answered = await webhookJsonQueryStore.TryAnswerAsync(input.UserId, obj.QueryId, rawJson!);
        if (!answered)
        {
            RpcErrors.RpcErrors400.QueryIdInvalid.ThrowRpcError();
        }

        return new TBoolTrue();
    }
}
