
using System.Security.Cryptography;
using System.Text;

namespace MyTelegram.Domain.Aggregates.AppCode;

[EnableAutoGeneration]
public class AppCodeAggregate : SnapshotAggregateRoot<AppCodeAggregate, AppCodeId, AppCodeSnapshot>
{
    private readonly int _expireMinutes = 10;
    private readonly int _maxAllowedSendCountPerDay = 100;
    private readonly int _maxFailedCount = 5;
    private readonly int _maxResendCount = 3;
    private readonly AppCodeState _state = new();

    public AppCodeAggregate(AppCodeId id) : base(id, SnapshotEveryFewVersionsStrategy.Default)
    {
        Register(_state);
    }

    public void CancelCode(RequestInfo requestInfo,
        string phoneNumber,
        string phoneCodeHash)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new AppCodeCanceledEvent(requestInfo, phoneNumber, phoneCodeHash));
    }

    public void ResendCode(RequestInfo requestInfo,
        string code,
        AppCodeType sentCodeType,
        long creationTime)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        var now = DateTime.UtcNow.ToTimestamp();
        if (_state.Canceled || _state.IsUsed || now > _state.Expire)
        {
            RpcErrors.RpcErrors400.PhoneCodeExpired.ThrowRpcError();
        }

        var sendDate = creationTime > 0
            ? DateTimeOffset.FromUnixTimeSeconds(creationTime).UtcDateTime
            : DateTime.UtcNow;
        var lastSendDate = _state.LastSmsCodeSendDate > _state.LastEmailCodeSendDate
            ? _state.LastSmsCodeSendDate
            : _state.LastEmailCodeSendDate;
        var effectiveTodaySentCount = lastSendDate.Date == sendDate.Date ? _state.TodaySentCount : 0;

        if (_state.ResendCount >= _maxResendCount || effectiveTodaySentCount >= _maxAllowedSendCountPerDay)
        {
            RpcErrors.RpcErrors406.SendCodeUnavailable.ThrowRpcError();
        }

        var userId = _state.UserId;
        var phoneNumber = _state.PhoneNumber ?? string.Empty;
        var email = _state.Email;
        var expire = _state.Expire;
        Emit(new AppCodeResendEvent(requestInfo, code, sentCodeType, creationTime, userId, phoneNumber, email, expire));
    }

    public void ResetLoginEmail(RequestInfo requestInfo,
        string code,
        long creationTime)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        if (_state.LoginEmailResetRequested)
        {
            RpcErrors.RpcErrors400.TaskAlreadyExists.ThrowRpcError();
        }

        var userId = _state.UserId;
        var phoneNumber = _state.PhoneNumber ?? string.Empty;
        var expire = _state.Expire;
        Emit(new AppCodeLoginEmailResetEvent(requestInfo, code, creationTime, userId, phoneNumber, expire));
    }

    public void RequirePaidAuth(RequestInfo requestInfo,
        long formId)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new AppCodePaidAuthRequiredEvent(requestInfo, formId));
    }

    public void CompletePaidAuth(RequestInfo requestInfo,
        long formId)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);
        Emit(new AppCodePaidAuthCompletedEvent(requestInfo, formId));
    }

    public void CheckSignInCode(RequestInfo requestInfo,
        string code,
        long userId)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);

        var isCodeValid = CheckCodeCore(code,
            _maxFailedCount,
            RpcErrors.RpcErrors400.PhoneCodeInvalid,
            RpcErrors.RpcErrors400.PhoneCodeExpired);

        Emit(new CheckSignInCodeCompletedEvent(requestInfo,
            isCodeValid,
            userId));
    }

    public void CheckSignUpCode(RequestInfo requestInfo,
        long userId,
        string phoneCodeHash,
        long accessHash,
        string phoneNumber,
        string firstName,
        string? lastName,
        bool noJoinedNotifications = false)
    {
        Specs.AggregateIsCreated.ThrowDomainErrorIfNotSatisfied(this);

        // auth.signUp carries no phone code, so the caller must have already proved possession of
        // it via auth.signIn. Comparing _state.Code against itself here would always succeed and
        // would let anyone register any phone number without ever seeing the SMS.
        if (!_state.SignUpAllowed && !_state.IsUsed && !_state.Canceled)
        {
            RpcErrors.RpcErrors400.PhoneCodeInvalid.ThrowRpcError();
        }

        var isCodeValid = CheckCodeCore(_state.Code,
            _maxFailedCount,
            RpcErrors.RpcErrors400.PhoneCodeInvalid,
            RpcErrors.RpcErrors400.PhoneCodeExpired);

        Emit(new CheckSignUpCodeCompletedEvent(requestInfo,
            isCodeValid,
            userId,
            accessHash,
            phoneNumber,
            firstName,
            lastName,
            noJoinedNotifications
        ));
    }

    public void CreateAppCode(RequestInfo requestInfo,
        long userId,
        string phoneNumber,
        string code,
        string phoneCodeHash,
        long creationTime,
        string? email = null,
        AppCodeType appCodeType = AppCodeType.SignInSmsCode)
    {
        Specs.AggregateIsNew.ThrowDomainErrorIfNotSatisfied(this);
        var expire = GetExpirationMinutes();

        Emit(new AppCodeCreatedEvent(requestInfo,
            userId,
            phoneNumber,
            code,
            expire,
            phoneCodeHash,
            creationTime,
            email,
            appCodeType));
    }

    protected override Task<AppCodeSnapshot> CreateSnapshotAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(new AppCodeSnapshot(_state.UserId, _state.Expire, _state.FailedCount, _state.PhoneNumber, _state.PhoneCodeHash, _state.Code,
            _state.Email, _state.LastSmsCodeSendDate, _state.LastEmailCodeSendDate, _state.TotalSentCount,
            _state.TodaySentCount, _state.AppCodeType, _state.LoginEmailResetRequested,
            _state.PaidAuthRequired, _state.PaidAuthFormId, _state.PaidAuthCompleted, _state.SignUpAllowed,
            _state.Canceled, _state.IsUsed, _state.ResendCount));
    }

    protected override Task LoadSnapshotAsync(AppCodeSnapshot snapshot, ISnapshotMetadata metadata,
        CancellationToken cancellationToken)
    {
        _state.LoadSnapshot(snapshot);

        return Task.CompletedTask;
    }

    private bool CheckCodeCore(string code, int maxFailedCount,
                RpcError? invalidCodeError = null,
        RpcError? codeExpiredError = null
    )
    {
        if (code.IsNullOrEmpty())
        {
            RpcErrors.RpcErrors400.PhoneCodeEmpty.ThrowRpcError();
        }

        if (_state.FailedCount >= maxFailedCount)
        {
            (invalidCodeError ?? RpcErrors.RpcErrors400.CodeInvalid).ThrowRpcError();
        }

        var now = DateTime.UtcNow.ToTimestamp();
        if (now > _state.Expire || _state.Canceled || _state.IsUsed)
        {
            (codeExpiredError ?? RpcErrors.RpcErrors400.PasswordRecoveryExpired).ThrowRpcError();
        }

        var expectedBytes = Encoding.UTF8.GetBytes(_state.Code.ToUpperInvariant());
        var actualBytes = Encoding.UTF8.GetBytes(code.ToUpperInvariant());
        return CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    private int GetExpirationMinutes()
    {
        return DateTime.UtcNow.AddMinutes(_expireMinutes).ToTimestamp();
    }
}