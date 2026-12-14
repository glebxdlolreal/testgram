namespace MyTelegram.Services.Services;

public abstract class BaseObjectHandler<TInput, TOutput> : IObjectHandler, ITransientDependency, IPolicyAwareHandler
    where TInput : IRequest<TOutput>
    where TOutput : IObject
{
    private IRpcFeaturePolicy? _featurePolicy;
    IRpcFeaturePolicy? IPolicyAwareHandler.FeaturePolicy { set => _featurePolicy = value; }

    protected int CurrentDate => (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    protected int DefaultPageSize => 50;

    public virtual async Task<IObject> HandleAsync(IRequestInput requestInput,
        IObject obj)
    {
        if (_featurePolicy != null)
        {
            await _featurePolicy.CheckAsync(requestInput, obj);
        }

        return await HandleCoreAsync(requestInput, (TInput)obj);
    }

    protected abstract Task<TOutput> HandleCoreAsync(IRequestInput request,
        TInput obj);
}