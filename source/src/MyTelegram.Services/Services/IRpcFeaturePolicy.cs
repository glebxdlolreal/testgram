namespace MyTelegram.Services.Services;

public interface IRpcFeaturePolicy
{
    ValueTask CheckAsync(IRequestInput input, IObject request);
}

internal interface IPolicyAwareHandler
{
    IRpcFeaturePolicy? FeaturePolicy { set; }
}
