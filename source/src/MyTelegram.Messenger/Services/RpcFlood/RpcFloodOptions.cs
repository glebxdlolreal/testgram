namespace MyTelegram.Messenger.Services.RpcFlood;

public sealed class RpcFloodOptions
{
    public Bucket Global { get; set; } = new() { Capacity = 120, PeriodSeconds = 10 };
    public Bucket Send { get; set; } = new() { Capacity = 20, PeriodSeconds = 10 };
    public Bucket Edit { get; set; } = new() { Capacity = 10, PeriodSeconds = 10 };
    public Bucket Search { get; set; } = new() { Capacity = 10, PeriodSeconds = 30 };

    public sealed class Bucket
    {
        public int Capacity { get; set; }
        public int PeriodSeconds { get; set; }
    }

    internal bool IsValid() => new[] { Global, Send, Edit, Search }.All(
        b => b is { Capacity: > 0 and <= 1_000_000, PeriodSeconds: > 0 and <= 86400 });
}
