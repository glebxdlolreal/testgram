using EventFlow.Queries;
using MyTelegram.Domain.Aggregates.Contact;
using MyTelegram.Messenger.DomainEventHandlers;
using MyTelegram.Messenger.Services.Contacts;
using MyTelegram.Queries;

namespace MyTelegram.Messenger.CommandServer.DomainEventHandlers;

public class UserDomainEventHandler(
    IObjectMessageSender objectMessageSender,
    ICommandBus commandBus,
    IIdGenerator idGenerator,
    IAckCacheService ackCacheService,
    IMessageAppService messageAppService,
    IOptionsMonitor<MyTelegramMessengerServerOptions> options,
    IRandomHelper randomHelper,
    IQueryProcessor queryProcessor,
    IUserAppService userAppService,
    ILogger<UserDomainEventHandler> logger)
    : DomainEventHandlerBase(objectMessageSender, commandBus, idGenerator, ackCacheService),
        ISubscribeSynchronousTo<UserAggregate, UserId, UserCreatedEvent>
{
    private readonly ICommandBus _commandBus = commandBus;

    public async Task HandleAsync(IDomainEvent<UserAggregate, UserId, UserCreatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        if (options.CurrentValue.SetPremiumToTrueAfterUserCreated)
        {
            var command = new UpdateUserPremiumStatusCommand(domainEvent.AggregateIdentity, true);
            await _commandBus.PublishAsync(command, default);
        }

        if (!domainEvent.AggregateEvent.Bot)
        {
            var welcomeMessage = "Welcome to Testgram (fork MyTelegram) 🎉\n\nYour account has been successfully created.\n\nRepository: https://github.com/glebxdlolreal/testgram";
            var sendMessageInput = new SendMessageInput(
                RequestInfo.Empty with
                {
                    UserId = MyTelegramConsts.NotificationServiceUserId,
                    AuthKeyId = domainEvent.AggregateEvent.RequestInfo.AuthKeyId,
                    PermAuthKeyId = domainEvent.AggregateEvent.RequestInfo.PermAuthKeyId,
                    Date = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    RequestId = Guid.NewGuid(),
                    DeviceType = DeviceType.Desktop
                },
                MyTelegramConsts.NotificationServiceUserId,
                new Peer(PeerType.User, domainEvent.AggregateEvent.UserId),
                welcomeMessage,
                randomHelper.NextInt64());

            await messageAppService.SendMessageAsync([sendMessageInput]);

            await LinkImportedContactsAndNotifyAsync(domainEvent.AggregateEvent, cancellationToken);
        }
    }

    private async Task LinkImportedContactsAndNotifyAsync(UserCreatedEvent created, CancellationToken cancellationToken)
    {
        var normalizedPhone = ContactPhoneHelper.NormalizePhone(created.PhoneNumber);
        if (string.IsNullOrEmpty(normalizedPhone) || created.UserId <= 0)
        {
            return;
        }

        try
        {
            var importedRows = await queryProcessor.ProcessAsync(
                new GetImportedContactsByPhoneQuery(normalizedPhone),
                cancellationToken);
            if (importedRows == null || importedRows.Count == 0)
            {
                return;
            }

            var importerIds = importedRows
                .Where(r => r.SelfUserId > 0 && r.SelfUserId != created.UserId)
                .Select(r => r.SelfUserId)
                .Distinct()
                .ToList();
            if (importerIds.Count == 0)
            {
                return;
            }

            var importers = (await userAppService.GetListAsync(importerIds))
                .ToDictionary(u => u.UserId);

            foreach (var row in importedRows)
            {
                if (row.SelfUserId <= 0 || row.SelfUserId == created.UserId)
                {
                    continue;
                }

                await _commandBus.PublishAsync(
                    new UpdateTargetUserIdCommand(
                        ImportedContactId.Create(row.SelfUserId, row.Phone),
                        row.SelfUserId,
                        row.Phone,
                        created.UserId),
                    default);

                await _commandBus.PublishAsync(
                    new CreateContactCommand(
                        ContactId.Create(row.SelfUserId, created.UserId),
                        row.SelfUserId,
                        created.UserId,
                        normalizedPhone,
                        row.FirstName,
                        row.LastName,
                        false),
                    default);

                if (!created.NoJoinedNotifications &&
                    importers.TryGetValue(row.SelfUserId, out var importer) &&
                    importer.IsDeleted != true &&
                    importer.ShowContactSignUpNotification)
                {
                    var signUpMessage = new SendMessageInput(
                        RequestInfo.Empty with
                        {
                            UserId = created.UserId,
                            Date = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                            RequestId = Guid.NewGuid(),
                            DeviceType = DeviceType.Desktop
                        },
                        created.UserId,
                        new Peer(PeerType.User, row.SelfUserId),
                        string.Empty,
                        randomHelper.NextInt64(),
                        sendMessageType: SendMessageType.MessageService,
                        messageType: MessageType.Text,
                        messageAction: new TMessageActionContactSignUp());

                    await messageAppService.SendMessageAsync([signUpMessage]);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to link imported contacts on sign-up for user {UserId}", created.UserId);
        }
    }
}
