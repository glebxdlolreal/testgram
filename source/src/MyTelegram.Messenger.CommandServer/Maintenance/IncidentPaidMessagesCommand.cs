using JsonSerializer = System.Text.Json.JsonSerializer;
using Microsoft.Extensions.Configuration;
using MongoDB.Driver;
using MyTelegram.Messenger.Services.Recovery;

namespace MyTelegram.Messenger.CommandServer.Maintenance;

internal static class IncidentPaidMessagesCommand
{
    public static async Task<int> RunAsync(IConfigurationSection config)
    {
        if (Environment.GetEnvironmentVariable("INCIDENT_MONGO_URI") is not { Length: > 0 } uri ||
            config["Database"] is not { Length: > 0 } name || config["Case"] is not { Length: > 0 } path ||
            config["Mode"] is not { } mode)
        {
            Console.Error.WriteLine("Set INCIDENT_MONGO_URI and IncidentPaidMessages:Database, :Case and :Mode.");
            return 2;
        }
        try
        {
            var json = await File.ReadAllTextAsync(path);
            using var client = new MongoClient(uri);
            if (config["Kind"] == "channel-media")
            {
                var purchase = JsonSerializer.Deserialize<PaidMediaRecovery.Case>(json)
                    ?? throw new InvalidDataException("Missing purchase");
                var result = await new PaidMediaRecovery(client.GetDatabase(name))
                    .RunAsync(purchase, mode, config["Digest"], config["Attestation"]);
                Console.WriteLine(JsonSerializer.Serialize(result));
                return 0;
            }
            if (config["Kind"] != null) throw new InvalidDataException("Unknown recovery kind");
            var request = JsonSerializer.Deserialize<PaidMessageRecovery.Case>(json)
                ?? throw new InvalidDataException("Missing case");
            var report = await new PaidMessageRecovery(client.GetDatabase(name))
                .RunAsync(request, mode, config["Digest"], config["Attestation"]);
            Console.WriteLine(JsonSerializer.Serialize(report));
            return 0;
        }
        catch (Exception e)
        {
            // Never log connection parameters, raw event payloads or user-supplied JSON.
            Console.Error.WriteLine(e is InvalidDataException ? e.Message : e.GetType().Name);
            return 1;
        }
    }
}
