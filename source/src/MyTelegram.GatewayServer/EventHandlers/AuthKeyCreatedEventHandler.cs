using MyTelegram.LayerTranscoding.MtProto;

namespace MyTelegram.GatewayServer.EventHandlers;

public sealed class AuthKeyCreatedEventHandler(
    IAuthKeyIdHelper authKeyIdHelper,
    IAuthKeyStore authKeyStore)
    : IEventHandler<AuthKeyCreatedIntegrationEvent>, ITransientDependency
{
    public async Task HandleEventAsync(AuthKeyCreatedIntegrationEvent eventData)
    {
        try
        {
            if (eventData.Data.Length == 256)
            {
                var authKeyId = authKeyIdHelper.GetAuthKeyId(eventData.Data);
                await authKeyStore.SetAuthKeyAsync(authKeyId, eventData.Data.ToArray(), eventData.IsPermanent).ConfigureAwait(false);
            }
        }
        finally
        {
            eventData.MemoryOwner?.Dispose();
        }
    }
}
