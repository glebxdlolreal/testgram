using System.Security.Cryptography;
using EventFlow.Queries;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Moq;
using MyTelegram.Converters.TLObjects.Interfaces;
using MyTelegram.Messenger.Services.ApiApps;
using MyTelegram.Messenger.Services.Auth;
using MyTelegram.Schema.Auth;
using MyTelegram.Services.TLObjectConverters;
using StackExchange.Redis;

namespace MyTelegram.Messenger.Tests.Layer229;

public sealed class FirebasePnvTests
{
    [Fact]
    public async Task Only_a_signed_live_proof_for_the_same_project_and_intent_is_accepted()
    {
        const string project = "12345", nonce = "challenge";
        const string issuer = "https://fpnv.googleapis.com/projects/" + project;
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var key = new ECDsaSecurityKey(ec) { KeyId = "test" };
        string Proof(bool testNumber) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = issuer,
            Claims = new Dictionary<string, object>
            {
                ["nonce"] = nonce, ["sub"] = "+12025550137", ["test_number"] = testNumber
            },
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.EcdsaSha256)
        });

        var token = Proof(false);
        Assert.Equal("12025550137", await FirebasePnvProvider.ValidateAsync(token, nonce, project, [key]));
        await Assert.ThrowsAsync<RpcException>(() => FirebasePnvProvider.ValidateAsync(token, "other", project, [key]));
        await Assert.ThrowsAsync<RpcException>(() => FirebasePnvProvider.ValidateAsync(token, nonce, "54321", [key]));
        await Assert.ThrowsAsync<RpcException>(() => FirebasePnvProvider.ValidateAsync(Proof(true), nonce, project, [key]));
        var missing = new FirebasePnvProvider(Microsoft.Extensions.Options.Options.Create(new MyTelegramMessengerServerOptions()), Mock.Of<IJwksProvider>());
        var error = await Assert.ThrowsAsync<RpcException>(() => missing.GetPayloadAsync(nonce));
        Assert.Equal("FIREBASE_PNV_UNAVAILABLE", error.RpcError.Message);
    }

    private sealed class TestProvider : IFirebasePnvProvider
    {
        public Task<string> GetPayloadAsync(string nonce) => Task.FromResult("""{"id":"firebase"}""");
        public Task<string> VerifyAsync(string nonce, string googleToken)
        {
            Assert.Equal(nonce, googleToken);
            return Task.FromResult("12025550137");
        }
    }

    [RedisFact]
    public async Task Intent_is_bound_to_one_key_and_consumed_once_before_signup()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable("TESTGRAM_TEST_REDIS")!);
        var key = Random.Shared.NextInt64(1, long.MaxValue - 1);
        var input = Mock.Of<IRequestInput>(i => i.PermAuthKeyId == key && i.Layer == 229);
        var other = Mock.Of<IRequestInput>(i => i.PermAuthKeyId == key + 1);
        var converter = Mock.Of<IAuthorizationConverter>(x => x.CreateSignUpAuthorization() == new TAuthorizationSignUpRequired());
        var converters = Mock.Of<ILayeredService<IAuthorizationConverter>>(x => x.GetConverter(229) == converter);
        var service = new FirebasePnvLogin(new TestProvider(), Mock.Of<IApiAppService>(), redis,
            Mock.Of<IAuthKeyBindingGuard>(), Mock.Of<IQueryProcessor>(), null!, null!, null!, null!, converters,
            null!, null!, null!, null!);
        var intent = Assert.IsType<TFirebasePnvIntent>(await service.InitAsync(input, new RequestInitFirebasePnvLogin()));
        var request = new RequestFinishFirebasePnvLogin { GoogleToken = intent.Nonce };
        await Assert.ThrowsAsync<RpcException>(() => service.FinishAsync(other, request));
        Assert.IsType<TAuthorizationSignUpRequired>(await service.FinishAsync(input, request));
        await Assert.ThrowsAsync<RpcException>(() => service.FinishAsync(input, request));
        Assert.True(await redis.GetDatabase().KeyExistsAsync($"auth:pnv:{key}"));
    }
}
