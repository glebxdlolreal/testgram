using MyTelegram.Converters.Services.Interfaces;
using MyTelegram.Schema.Auth;
using MyTelegram.Schema.Help;
using MyTelegram.Services.ApiApps;
using IAuthorization = MyTelegram.Schema.Auth.IAuthorization;
using TAuthorization = MyTelegram.Schema.Auth.TAuthorization;

namespace MyTelegram.Converters.TLObjects.LatestLayer;

internal sealed class AuthorizationConverter(
    IObjectMapper objectMapper,
    ISessionLocationResolver sessionLocationResolver,
    IApiAppLookup? apiAppLookup = null) : IAuthorizationConverter, ITransientDependency
{
    
    public int Layer => Layers.LayerLatest;

    public IAuthorization CreateAuthorization(IUser? user, bool setupPasswordRequired = false)
    {
        if (user == null)
        {
            return new TAuthorizationSignUpRequired
            {
                TermsOfService = new TTermsOfService
                {
                    Entities = new TVector<IMessageEntity>(),
                    Id = new TDataJSON
                    {
                        Data =
                            "{\"country\":\"US\",\"min_age\":false,\"terms_key\":\"TERMS_OF_SERVICE\",\"terms_lang\":\"en\",\"terms_version\":1,\"terms_hash\":\"7dca806cb8d387c07c778ce9ef6aac04\"}"
                    },
                    Text =
                        "By signing up for MyTelegram, you agree not to:\n\n- Use our service to send spam or scam users.\n- Promote violence on publicly viewable Telegram bots, groups or channels.\n- Post pornographic content on publicly viewable MyTelegram bots, groups or channels.\n\nWe reserve the right to update these Terms of Service later."
                }
            };
        }

        return new TAuthorization
        {
            User = user,
            SetupPasswordRequired = setupPasswordRequired,
            OtherwiseReloginDays = setupPasswordRequired ? 1 : null
        };
    }

    public IAuthorization CreateSignUpAuthorization()
    {
        return new TAuthorizationSignUpRequired
        {
            TermsOfService = new TTermsOfService
            {
                Entities = new TVector<IMessageEntity>(),
                Id = new TDataJSON
                {
                    Data =
                        "{\"country\":\"US\",\"min_age\":false,\"terms_key\":\"TERMS_OF_SERVICE\",\"terms_lang\":\"en\",\"terms_version\":1,\"terms_hash\":\"7dca806cb8d387c07c778ce9ef6aac04\"}"
                },
                Text =
                    "By signing up for MyTelegram, you agree not to:\n\n- Use our service to send spam or scam users.\n- Promote violence on publicly viewable Telegram bots, groups or channels.\n- Post pornographic content on publicly viewable MyTelegram bots, groups or channels.\n\nWe reserve the right to update these Terms of Service later."
            }
        };
    }

    public Schema.IAuthorization ToAuthorization(IDeviceReadModel deviceReadModel, long selfPermAuthKeyId = -1)
    {
        var authorization = objectMapper.Map<IDeviceReadModel, Schema.TAuthorization>(deviceReadModel);
        if (apiAppLookup != null && apiAppLookup.TryGetCached(deviceReadModel.ApiId, out var app) && app != null)
        {
            if (!string.IsNullOrWhiteSpace(app.Title))
            {
                authorization.AppName = app.Title;
            }

            authorization.OfficialApp = app.IsOfficial;
            if (string.IsNullOrWhiteSpace(authorization.Platform) && !string.IsNullOrWhiteSpace(app.Platform))
            {
                authorization.Platform = app.Platform;
            }
        }

        if (string.IsNullOrWhiteSpace(authorization.Platform))
        {
            authorization.Platform = !string.IsNullOrWhiteSpace(deviceReadModel.LangPack)
                ? deviceReadModel.LangPack
                : deviceReadModel.ApiId == 4
                    ? "android"
                    : authorization.Platform;
        }
        var location = sessionLocationResolver.Resolve(deviceReadModel);
        authorization.Country = location.Country;
        authorization.Region = location.Region;

        authorization.EncryptedRequestsDisabled = deviceReadModel.EncryptedRequestsDisabled;
        authorization.CallRequestsDisabled = deviceReadModel.CallRequestsDisabled;
        authorization.DateActive = deviceReadModel.DateActive > 0 ? deviceReadModel.DateActive : deviceReadModel.DateCreated;
        // Sessions are unconfirmed until confirmed via account.changeAuthorizationSettings or older than 7 days.
        var sevenDaysAgo = (int)DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeSeconds();
        authorization.Unconfirmed = !deviceReadModel.Confirmed &&
                                    deviceReadModel.DateCreated > sevenDaysAgo &&
                                    selfPermAuthKeyId != deviceReadModel.PermAuthKeyId;

        authorization.Current = selfPermAuthKeyId == deviceReadModel.PermAuthKeyId;
        if (authorization.Current)
        {
            // Per Telegram MTProto spec: for the current session, hash is always 0.
            authorization.Hash = 0;
        }

        return authorization;
    }

    public IWebAuthorization ToWebAuthorization(IDeviceReadModel deviceReadModel, long selfPermAuthKeyId = -1)
    {
        var authorization = objectMapper.Map<IDeviceReadModel, TWebAuthorization>(deviceReadModel);
        var location = sessionLocationResolver.Resolve(deviceReadModel);
        authorization.Region = location.Region;
        authorization.Domain = deviceReadModel.Parameters?.TryGetValue("domain", out var domain) == true ? domain : string.Empty;

        return authorization;
    }

    public IReadOnlyList<Schema.IAuthorization> ToAuthorizations(IReadOnlyCollection<IDeviceReadModel> deviceReadModels,
        long selfPermAuthKeyId = -1)
    {
        return deviceReadModels.Select(p => ToAuthorization(p, selfPermAuthKeyId)).ToList();
    }

    public IReadOnlyList<IWebAuthorization> ToWebAuthorizations(IReadOnlyCollection<IDeviceReadModel> deviceReadModels,
        long selfPermAuthKeyId = -1)
    {
        return deviceReadModels.Select(p => ToWebAuthorization(p, selfPermAuthKeyId)).ToList();
    }
}
