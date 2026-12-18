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
            var request = JsonSerializer.Deserialize<PaidMessageRecovery.Case>(await File.ReadAllTextAsync(path))
                ?? throw new InvalidDataException("Missing case");
            using var client = new MongoClient(uri);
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
