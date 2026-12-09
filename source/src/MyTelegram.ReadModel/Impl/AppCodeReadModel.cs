namespace MyTelegram.ReadModel.Impl;

public class AppCodeReadModel :
    IAppCodeReadModel,
    IAmReadModelFor<AppCodeAggregate, AppCodeId, AppCodeCreatedEvent>,
    IAmReadModelFor<AppCodeAggregate, AppCodeId, AppCodeResendEvent>,
    IAmReadModelFor<AppCodeAggregate, AppCodeId, AppCodeCanceledEvent>,
    IAmReadModelFor<AppCodeAggregate, AppCodeId, AppCodeLoginEmailResetEvent>
{
    public virtual string AppCodeId { get; private set; } = null!;
    public virtual string Code { get; private set; } = null!;
    public virtual long CreationTime { get; private set; }
    public virtual int Expire { get; private set; }
    public virtual string Id { get; private set; } = null!;
    public virtual string PhoneCodeHash { get; private set; } = null!;
    public virtual string PhoneNumber { get; private set; } = null!;
    public virtual string? Email { get; private set; }
    public virtual long UserId { get; private set; }
    public virtual bool Canceled { get; private set; }
    public virtual AppCodeType AppCodeType { get; private set; } = AppCodeType.SignInSmsCode;
    public virtual bool LoginEmailResetRequested { get; private set; }
    public virtual int TotalSentCount { get; private set; } = 1;
    public virtual long? Version { get; set; }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<AppCodeAggregate, AppCodeId, AppCodeCreatedEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        Id = domainEvent.AggregateIdentity.Value;
        AppCodeId = domainEvent.AggregateIdentity.Value;
        UserId = domainEvent.AggregateEvent.UserId;
        PhoneNumber = domainEvent.AggregateEvent.PhoneNumber;
        Code = domainEvent.AggregateEvent.Code;
        Expire = domainEvent.AggregateEvent.Expire;
        PhoneCodeHash = domainEvent.AggregateEvent.PhoneCodeHash;
        CreationTime = domainEvent.AggregateEvent.CreationTime;
        Email = domainEvent.AggregateEvent.Email;
        AppCodeType = domainEvent.AggregateEvent.AppCodeType == AppCodeType.Unknown
            ? AppCodeType.SignInSmsCode
            : domainEvent.AggregateEvent.AppCodeType;
        Canceled = false;
        LoginEmailResetRequested = false;
        TotalSentCount = 1;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<AppCodeAggregate, AppCodeId, AppCodeResendEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        Code = domainEvent.AggregateEvent.Code;
        AppCodeType = domainEvent.AggregateEvent.SentCodeType;
        CreationTime = domainEvent.AggregateEvent.CreationTime;
        TotalSentCount = Math.Max(TotalSentCount, 1) + 1;

        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<AppCodeAggregate, AppCodeId, AppCodeCanceledEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        Canceled = true;
        return Task.CompletedTask;
    }

    public Task ApplyAsync(IReadModelContext context,
        IDomainEvent<AppCodeAggregate, AppCodeId, AppCodeLoginEmailResetEvent> domainEvent,
        CancellationToken cancellationToken)
    {
        LoginEmailResetRequested = true;
        Code = domainEvent.AggregateEvent.Code;
        AppCodeType = AppCodeType.SignInSmsCode;
        CreationTime = domainEvent.AggregateEvent.CreationTime;

        return Task.CompletedTask;
    }
}
