using MyTelegram.Messenger.Services.Email;

namespace MyTelegram.Messenger.CommandServer.DomainEventHandlers;

public class SendAppCodeEventHandler(
    ILogger<SendAppCodeEventHandler> logger,
    IEventBus eventBus,
    IMessageAppService messageAppService,
    IRandomHelper randomHelper,
    IEmailSender? emailSender = null)
    :
        ISubscribeSynchronousTo<AppCodeAggregate, AppCodeId, AppCodeCreatedEvent>,
        ISubscribeSynchronousTo<AppCodeAggregate, AppCodeId, AppCodeResendEvent>,
        ISubscribeSynchronousTo<AppCodeAggregate, AppCodeId, AppCodeCanceledEvent>,
        ISubscribeSynchronousTo<AppCodeAggregate, AppCodeId, AppCodeLoginEmailResetEvent>
{
    public Task HandleAsync(IDomainEvent<AppCodeAggregate, AppCodeId, AppCodeCreatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var e = domainEvent.AggregateEvent;
        return DeliverCodeAsync(e.UserId, e.PhoneNumber, e.Code, e.Expire, e.Email, e.AppCodeType, "created");
    }

    public Task HandleAsync(IDomainEvent<AppCodeAggregate, AppCodeId, AppCodeResendEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var e = domainEvent.AggregateEvent;
        return DeliverCodeAsync(e.UserId, e.PhoneNumber, e.Code, e.Expire, e.Email, e.SentCodeType, "resent");
    }

    public Task HandleAsync(IDomainEvent<AppCodeAggregate, AppCodeId, AppCodeCanceledEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        logger.LogInformation("### App code canceled: phoneNumber: {PhoneNumber}, hash: {Hash}",
            domainEvent.AggregateEvent.PhoneNumber,
            domainEvent.AggregateEvent.PhoneCodeHash);
        return Task.CompletedTask;
    }

    public Task HandleAsync(IDomainEvent<AppCodeAggregate, AppCodeId, AppCodeLoginEmailResetEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        var e = domainEvent.AggregateEvent;
        return DeliverCodeAsync(e.UserId, e.PhoneNumber, e.Code, e.Expire, email: null, AppCodeType.SignInSmsCode, "login-email-reset");
    }

    private async Task DeliverCodeAsync(
        long userId,
        string phoneNumber,
        string code,
        int expire,
        string? email,
        AppCodeType appCodeType,
        string reason)
    {
        logger.LogInformation("### Send app code ({Reason}, {Type}): phoneNumber: {PhoneNumber}, userId: {UserId}",
            reason,
            appCodeType,
            phoneNumber,
            userId);

        if (appCodeType == AppCodeType.SignInEmailCode && !string.IsNullOrEmpty(email) && emailSender != null)
        {
            await emailSender.SendVerificationCodeAsync(email, "Testgram Login Code", code, "Your login code is:");
            return;
        }

        if (appCodeType == AppCodeType.SignInSmsCode || userId == 0)
        {
            await eventBus.PublishAsync(new AppCodeCreatedIntegrationEvent(userId, phoneNumber, code, expire));
        }

        if (userId != 0 && appCodeType is AppCodeType.SignInAppCode or AppCodeType.SignInSmsCode)
        {
            var message =
                $"Login code: {code}. Do not give this code to anyone, even if they say they are from Telegram!\n\nThis code can be used to log in to your Telegram account. We never ask it for anything else.\n\nIf you didn't request this code by trying to log in on another device, simply ignore this message.\n\nPowered by Testgram\nhttps://github.com/glebxdlolreal/testgram";
            var entities = new TVector<IMessageEntity>
            {
                new TMessageEntityBold { Offset = 0, Length = 11 },
                new TMessageEntitySpoiler { Offset = 12, Length = code.Length },
                new TMessageEntityBold { Offset = 22, Length = 3 },
                new TMessageEntityBold { Offset = message.Length - 48, Length = 11 },
            };

            var sendMessageInput = new SendMessageInput(
                RequestInfo.Empty with
                {
                    UserId = MyTelegramConsts.NotificationServiceUserId,
                    Layer = MyTelegramConsts.Layer,
                    Date = DateTime.UtcNow.ToTimestamp(),
                    RequestId = Guid.NewGuid()
                },
                MyTelegramConsts.NotificationServiceUserId,
                new Peer(PeerType.User, userId),
                message,
                randomHelper.NextInt64(),
                entities: entities
            );

            await messageAppService.SendMessageAsync([sendMessageInput]);
        }
    }
}
