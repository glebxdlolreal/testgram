using MyTelegram.Messenger.Services.Widgets;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Tests.Feed;

public sealed class WidgetQueryValidationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sign_data_accepts_optional_or_empty_payload(bool includePayload)
    {
        var payload = includePayload ? ",\"payload\":\"\"" : string.Empty;

        WidgetQueryValidation.Validate(SignData(payload), 42).ShouldBeFalse();
    }

    [Fact]
    public void Sign_data_rejects_wrong_domain()
    {
        var exception = Should.Throw<RpcException>(() => WidgetQueryValidation.Validate(SignData(domain: "bot43"), 42));

        exception.RpcError.Message.ShouldBe("DATA_INVALID");
    }

    [Fact]
    public void Sign_data_rejects_expired_timestamp()
    {
        var exception = Should.Throw<RpcException>(() => WidgetQueryValidation.Validate(
            SignData(timestamp: DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 301), 42));

        exception.RpcError.Message.ShouldBe("DATA_INVALID");
    }

    [Fact]
    public void Sign_data_rejects_signature_with_wrong_length()
    {
        var exception = Should.Throw<RpcException>(() => WidgetQueryValidation.Validate(
            SignData(signature: Convert.ToBase64String(new byte[63])), 42));

        exception.RpcError.Message.ShouldBe("DATA_INVALID");
    }

    private static TWidgetQueryTypeSignData SignData(string? payload = null, string domain = "bot42",
        long? timestamp = null, string? signature = null)
    {
        var payloadField = payload ?? string.Empty;
        var json = $$"""{"signature":"{{signature ?? Convert.ToBase64String(new byte[64])}}","address":"wallet-address","timestamp":{{timestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()}},"domain":"{{domain}}"{{payloadField}}}""";
        return new TWidgetQueryTypeSignData
        {
            Wallet = new TUserWallet
            {
                Address = "wallet-address",
                Balance = 0,
                PublicKey = new byte[] { 1 },
                StateInit = new byte[] { 2 }
            },
            SignData = new TDataJSON { Data = json }
        };
    }
}
