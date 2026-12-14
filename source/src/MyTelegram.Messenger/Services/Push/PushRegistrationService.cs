using MyTelegram.Domain.Aggregates.PushDevice;

namespace MyTelegram.Messenger.Services.Push;

public sealed class PushRegistrationService(IQueryProcessor queries, ICommandBus commands) : ITransientDependency
{
    public async Task RemoveAsync(IRequestInput input, IReadOnlyCollection<long> keys, int? type = null, string? keep = null)
    {
        if (keys.Count == 0) return;
        var devices = await queries.ProcessAsync(new GetPushDevicesQuery(input.UserId));
        foreach (var device in devices.Where(d => d.UserId == input.UserId && keys.Contains(d.PermAuthKeyId) &&
                     (type == null || type == d.TokenType) && d.Token != keep))
        {
            var info = input.ToRequestInfo() with { PermAuthKeyId = device.PermAuthKeyId };
            var id = PushDeviceId.Create(device.Token, input.UserId);
            if (device.Id == PushDeviceId.CreateLegacy(device.Token).Value) id = PushDeviceId.CreateLegacy(device.Token);
            await commands.PublishAsync(new UnRegisterDeviceCommand(id, info, device.TokenType, device.Token, []));
        }
    }
}
