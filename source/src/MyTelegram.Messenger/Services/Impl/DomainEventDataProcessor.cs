namespace MyTelegram.Messenger.Services.Impl;

public class DomainEventDataProcessor(ICachedReadModelUpdater cachedReadModelManager) : IDataProcessor<IDomainEvent>, ITransientDependency
{
    public Task ProcessAsync(IDomainEvent data, CancellationToken cancellationToken = default)
    {
        return cachedReadModelManager.UpdateAsync([data], cancellationToken);
    }
}