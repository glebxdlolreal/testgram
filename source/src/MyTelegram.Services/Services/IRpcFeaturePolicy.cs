namespace MyTelegram.Services.Services;

public interface IRpcSessionGuard
{
    /// <returns>True only for a verified active account, not login or bootstrap traffic.</returns>
    ValueTask<bool> ValidateSessionAsync(IRequestInput input, IObject request);
}

public interface IRpcFeaturePolicy
{
    ValueTask CheckAsync(IRequestInput input, IObject request);
}

internal interface IPolicyAwareHandler
{
    IRpcFeaturePolicy? FeaturePolicy { set; }
}
