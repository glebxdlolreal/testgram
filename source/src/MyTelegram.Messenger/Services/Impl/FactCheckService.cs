using MongoDB.Driver;

namespace MyTelegram.Messenger.Services.Impl;

public sealed class FactCheckService(IMongoDatabase mongoDatabase)
    : IFactCheckService, ITransientDependency
{
    public Task<bool> CanEditFactCheckAsync(long userId, CancellationToken cancellationToken = default)
    {
        return FactCheckHelper.CanEditFactCheckAsync(mongoDatabase, userId, cancellationToken);
    }

    public Task<FactCheckEditorInfo> GetEditorInfoAsync(long userId, CancellationToken cancellationToken = default)
    {
        return FactCheckHelper.GetEditorInfoAsync(mongoDatabase, userId, cancellationToken);
    }
}
