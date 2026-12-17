using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using MyTelegram.Domain.Aggregates.Device;
using System.Text.Json;
using MyTelegram.Messenger.Options;

namespace MyTelegram.Messenger.Services.Auth;

/// <summary>
/// Enforces Telegram's 24-hour session freshness checks for sensitive account operations
/// (<c>account.sendChangePhoneCode</c>, <c>account.changePhone</c>, <c>account.resetAuthorization</c>).
/// </summary>
public interface ISessionFreshnessChecker
{
    Task EnsureMatureAsync(IRequestInput input, CancellationToken cancellationToken = default);
    Task EnsureFreshForChangePhoneAsync(IRequestInput input, CancellationToken cancellationToken = default);
    Task EnsureFreshForResetAuthorizationAsync(IRequestInput input, CancellationToken cancellationToken = default);
}

public sealed class SessionFreshnessChecker(
    IMongoDatabase database,
    IOptionsMonitor<SessionFreshnessOptions> options)
    : ISessionFreshnessChecker, ISingletonDependency
{
    public Task EnsureFreshForChangePhoneAsync(IRequestInput input, CancellationToken cancellationToken = default) =>
        EnsureFreshCoreAsync(input, RpcErrors.RpcErrors406.FreshChangePhoneForbidden, cancellationToken);

    public Task EnsureFreshForResetAuthorizationAsync(IRequestInput input, CancellationToken cancellationToken = default) =>
        EnsureFreshCoreAsync(input, RpcErrors.RpcErrors406.FreshResetAuthorisationForbidden, cancellationToken);

    public Task EnsureMatureAsync(IRequestInput input, CancellationToken cancellationToken = default) =>
        EnsureFreshCoreAsync(input, null, cancellationToken);

    private async Task EnsureFreshCoreAsync(IRequestInput input, RpcError? error, CancellationToken cancellationToken)
    {
        var opts = options.CurrentValue;
        if (!opts.EnforceFreshness || opts.MinSessionAgeSeconds <= 0)
            return;

        if (input.PermAuthKeyId == 0 || input.UserId <= 0)
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();

        // A permanent key can outlive several logins. Use the last binding, never
        // the creation date of the device. AggregateId + sequence is indexed.
        var filter = Builders<BsonDocument>.Filter;
        var latest = await database.GetCollection<BsonDocument>("eventflow.events")
            .Find(filter.Eq("AggregateId", DeviceId.Create(input.PermAuthKeyId).Value) &
                  filter.Regex("Metadata", new BsonRegularExpression("BindUidToDeviceEvent|DeviceAuthKeyUnRegisteredEvent")))
            .SortByDescending(x => x["AggregateSequenceNumber"])
            .Project(Builders<BsonDocument>.Projection.Include("Data").Include("Metadata"))
            .FirstOrDefaultAsync(cancellationToken);

        if (latest == null || !latest["Metadata"].AsString.Contains("BindUidToDeviceEvent", StringComparison.Ordinal))
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();

        using var data = JsonDocument.Parse(latest!["Data"].AsString);
        var binding = data.RootElement;
        var date = binding.GetProperty("Date").GetInt64();
        if (binding.GetProperty("UserId").GetInt64() != input.UserId || date <= 0)
            RpcErrors.RpcErrors401.AuthKeyUnregistered.ThrowRpcError();

        var remaining = date + opts.MinSessionAgeSeconds - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (remaining <= 0)
            return;

        if (error != null)
            error.Value.ThrowRpcError();
        RpcErrors.RpcErrors400.SessionTooFreshX.ThrowRpcError((int)Math.Min(remaining, int.MaxValue));
    }
}
