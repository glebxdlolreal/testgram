namespace MyTelegram.Messenger.Tests;

internal sealed class RedisFactAttribute : FactAttribute
{
    public RedisFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TESTGRAM_TEST_REDIS")))
            Skip = "Set TESTGRAM_TEST_REDIS to an isolated Redis endpoint.";
    }
}
