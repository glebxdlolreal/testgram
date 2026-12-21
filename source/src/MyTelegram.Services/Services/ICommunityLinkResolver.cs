namespace MyTelegram.Services.Services;

/// <summary>Restores viewer-specific community links on peers in an RPC response.</summary>
public interface ICommunityLinkResolver
{
    Task ApplyAsync(long userId, IObject result);
}
