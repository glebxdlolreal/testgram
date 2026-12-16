using EventFlow.Queries;
using MyTelegram.ApiApps;
using MyTelegram.Messenger.Services.AccountDeletion;
using MyTelegram.Messenger.Services.ApiApps;
using MyTelegram.Messenger.Services.Bots;
using MyTelegram.Queries;
using MyTelegram.Services.ApiApps;
using StackExchange.Redis;

namespace MyTelegram.Messenger.CommandServer.EventHandlers;

/// <summary>
/// Handles integration events published by the standalone <c>MyTelegram.MyPortal</c> service
/// (<c>mytestgram.xie.su</c>): delivers web-login confirmation codes from service account
/// <c>777000</c>, executes permanent account deletions through <see cref="IAccountDeletionService"/>,
/// and invalidates the local <c>api_apps</c> cache on create/edit/revoke.
/// </summary>
public sealed class WebPortalEventHandler(
    IUserAppService userAppService,
    IQueryProcessor queryProcessor,
    IMessageAppService messageAppService,
    IAccountDeletionService accountDeletionService,
    IApiAppLookup apiAppLookup,
    IRandomHelper randomHelper,
    IConnectionMultiplexer redis,
    IBotFatherBotService botFather,
    ILogger<WebPortalEventHandler> logger)
    : IEventHandler<WebPortalLoginCodeRequestedEvent>,
      IEventHandler<WebPortalDeleteAccountRequestedEvent>,
      IEventHandler<BotFatherWebRequest>,
      IEventHandler<ApiAppCacheInvalidatedEvent>,
      ITransientDependency
{
    private static readonly TimeSpan ResultTtl = TimeSpan.FromSeconds(60);

    public async Task HandleEventAsync(BotFatherWebRequest request)
    {
        var cache = redis.GetDatabase();
        if (request.ExpiresAt < DateTimeOffset.UtcNow.ToUnixTimeSeconds() ||
            !await cache.StringSetAsync($"botfather:web:{request.CorrelationId:N}", 1, ResultTtl, when: When.NotExists)) return;

        string result;
        try
        {
            var owner = await userAppService.GetAsync((long?)request.OwnerId);
            result = owner == null || owner.IsDeleted == true || owner.Bot || PeerKindHelper.IsSystemUserId(owner.UserId)
                ? "error:ACCOUNT_UNAVAILABLE"
                : request.Command.Action == "auth" ? "true" : await botFather.ManageAsync(owner.UserId, request.Command);
        }
        catch (Exception failure)
        {
            logger.LogError("BotFather request {Id} failed with {Error}", request.CorrelationId, failure.GetType().Name);
            result = "error:OPERATION_FAILED";
        }
        await PublishCommandResultAsync(request.CorrelationId, result);
    }

    public async Task HandleEventAsync(WebPortalLoginCodeRequestedEvent eventData)
    {
        try
        {
            var user = await userAppService.GetAsync((long?)eventData.UserId);
            if (user == null || user.IsDeleted == true || user.Bot || PeerKindHelper.IsSystemUserId(user.UserId))
            {
                await PublishCommandResultAsync(eventData.CorrelationId, "error:ACCOUNT_UNAVAILABLE");
                return;
            }

            var langCode = await ResolveUserLanguageAsync(user.UserId, eventData.PreferredLang);
            var built = WebPortalServiceNotificationBuilder.BuildLoginCodeMessage(
                user.FirstName,
                eventData.Code,
                eventData.Domain,
                eventData.BrandName,
                langCode);

            var sendMessageInput = new SendMessageInput(
                RequestInfo.Empty with
                {
                    UserId = MyTelegramConsts.NotificationServiceUserId,
                    Layer = MyTelegramConsts.Layer,
                    Date = DateTime.UtcNow.ToTimestamp(),
                    RequestId = Guid.NewGuid()
                },
                MyTelegramConsts.NotificationServiceUserId,
                new Peer(PeerType.User, user.UserId),
                built.Message,
                randomHelper.NextInt64(),
                entities: built.Entities);

            await messageAppService.SendMessageAsync([sendMessageInput]);
            await PublishCommandResultAsync(eventData.CorrelationId, "ok");

            logger.LogInformation("Delivered web portal login code from 777000 to user {UserId} (lang={Lang})",
                user.UserId, langCode);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to deliver web portal login code to user {UserId}", eventData.UserId);
            await PublishCommandResultAsync(eventData.CorrelationId, "error:DELIVERY_FAILED");
        }
    }

    public async Task HandleEventAsync(WebPortalDeleteAccountRequestedEvent eventData)
    {
        try
        {
            var user = await userAppService.GetAsync((long?)eventData.UserId);
            if (user == null || user.IsDeleted == true)
            {
                await PublishCommandResultAsync(eventData.CorrelationId, "error:ACCOUNT_NOT_FOUND");
                return;
            }

            if (accountDeletionService.IsProtectedFromDeletion(user))
            {
                logger.LogWarning("Web portal refused deletion of protected account {UserId}", eventData.UserId);
                await PublishCommandResultAsync(eventData.CorrelationId, "error:PROTECTED_ACCOUNT");
                return;
            }

            await accountDeletionService.DeleteAccountAsync(eventData.UserId, eventData.Reason ?? string.Empty);
            await PublishCommandResultAsync(eventData.CorrelationId, "ok");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to delete account {UserId} requested by web portal", eventData.UserId);
            await PublishCommandResultAsync(eventData.CorrelationId, "error:DELETE_FAILED");
        }
    }

    public Task HandleEventAsync(ApiAppCacheInvalidatedEvent eventData)
    {
        apiAppLookup.Invalidate(eventData.ApiId);
        return Task.CompletedTask;
    }

    private async Task<string> ResolveUserLanguageAsync(long userId, string preferredLang)
    {
        try
        {
            var devices = await queryProcessor.ProcessAsync(new GetDeviceByUserIdQuery(userId));
            var latest = devices
                .Where(d => d.IsActive)
                .OrderByDescending(d => d.DateActive)
                .ThenByDescending(d => d.DateCreated)
                .FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(latest?.LangCode))
            {
                return latest.LangCode;
            }

            if (!string.IsNullOrWhiteSpace(latest?.SystemLangCode))
            {
                return latest.SystemLangCode;
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not read device language for user {UserId}, falling back to HTTP Accept-Language", userId);
        }

        return string.IsNullOrWhiteSpace(preferredLang) ? "en" : preferredLang;
    }

    private async Task PublishCommandResultAsync(Guid correlationId, string status)
    {
        if (correlationId == Guid.Empty)
        {
            return;
        }

        var id = correlationId.ToString("N");
        var db = redis.GetDatabase();
        await db.StringSetAsync(ApiAppConsts.CommandResultKeyPrefix + id, status, ResultTtl);
        await redis.GetSubscriber().PublishAsync(RedisChannel.Literal(ApiAppConsts.CommandResultChannelPrefix + id), status);
    }
}
