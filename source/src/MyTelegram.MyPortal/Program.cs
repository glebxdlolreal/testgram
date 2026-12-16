using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using MyTelegram.Abstractions;
using MyTelegram.Core;
using MyTelegram.EventBus.RabbitMQ;
using MyTelegram.EventBus.RabbitMQ.Extensions;
using MyTelegram.MyPortal;
using MyTelegram.MyPortal.Endpoints;
using MyTelegram.MyPortal.Services;
using MyTelegram.MyPortal.Views;
using MyTelegram.Services.Serializers;
using Serilog;
using Serilog.Sinks.SystemConsole.Themes;
using StackExchange.Redis;

Log.Logger = new LoggerConfiguration()
    .Enrich.FromLogContext()
    .WriteTo.Async(c => c.Console(theme: AnsiConsoleTheme.Code))
    .CreateLogger();

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((ctx, cfg) => cfg
    .ReadFrom.Configuration(ctx.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Async(c => c.Console(theme: AnsiConsoleTheme.Code)));

builder.Services.Configure<PortalOptions>(builder.Configuration.GetSection(PortalOptions.SectionName));
builder.Services.Configure<EventBusRabbitMqOptions>(builder.Configuration.GetSection("RabbitMQ:EventBus"));
builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetSection("RabbitMQ:Connections:Default"));

builder.Services.AddSingleton<IMongoClient>(_ =>
{
    var conn = builder.Configuration.GetConnectionString("Default") ?? "mongodb://mongodb:27017";
    return new MongoClient(conn);
});

builder.Services.AddSingleton<IMongoDatabase>(sp =>
{
    var dbName = builder.Configuration.GetValue<string>("App:ReadModelDatabaseName")
                 ?? builder.Configuration.GetValue<string>("App:DatabaseName")
                 ?? "tg";
    return sp.GetRequiredService<IMongoClient>().GetDatabase(dbName);
});

builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
{
    var redisConn = builder.Configuration.GetValue<string>("Redis:Configuration") ?? "redis:6379";
    return ConnectionMultiplexer.Connect(redisConn);
});

builder.Services.AddMyTelegramRabbitMqEventBus();
builder.Services.AddTransient<IEventDataSerializer<BotFatherWebRequest>, BotFatherWebSerializer>();
builder.Services.AddTransient<IEventDataSerializer<WebPortalLoginCodeRequestedEvent>, WebPortalLoginCodeRequestedEventDataSerializer>();
builder.Services.AddTransient<IEventDataSerializer<WebPortalDeleteAccountRequestedEvent>, WebPortalDeleteAccountRequestedEventDataSerializer>();
builder.Services.AddTransient<IEventDataSerializer<ApiAppCacheInvalidatedEvent>, ApiAppCacheInvalidatedEventDataSerializer>();

builder.Services.AddSingleton<SecretProtector>();
builder.Services.AddSingleton<IPublicKeyProvider, ConfiguredPublicKeyProvider>();
builder.Services.AddSingleton<IPortalCommandWaiter, RedisPortalCommandWaiter>();
builder.Services.AddSingleton<IPortalAuthService, PortalAuthService>();
builder.Services.AddSingleton<IPortalAppRepository, PortalAppRepository>();
builder.Services.AddSingleton<IPortalAccountDeletionService, PortalAccountDeletionService>();
builder.Services.AddSingleton<PortalHtmlRenderer>();

builder.Services.Configure<ForwardedHeadersOptions>(opts =>
{
    opts.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    opts.KnownIPNetworks.Clear();
    opts.KnownProxies.Clear();
});

var app = builder.Build();

app.UseForwardedHeaders();
app.MapBotFather();
app.UseRouting();

app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["X-Frame-Options"] = "DENY";
    ctx.Response.Headers["Referrer-Policy"] = "same-origin";
    await next();
});

app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = static ctx =>
    {
        ctx.Context.Response.Headers.CacheControl = "public, max-age=3600";
    }
});

// Ensure MongoDB indexes & counter exist on startup without blocking if Mongo is momentarily warming up.
using (var scope = app.Services.CreateScope())
{
    try
    {
        var repo = scope.ServiceProvider.GetRequiredService<IPortalAppRepository>();
        await repo.EnsureIndexesAsync();
    }
    catch (Exception ex)
    {
        Log.Warning(ex, "Could not initialize api_apps indexes during startup");
    }
}

app.MapPortalEndpoints();

app.Run();

public partial class Program;
