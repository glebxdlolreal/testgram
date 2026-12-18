// See https://aka.ms/new-console-template for more information

using Microsoft.AspNetCore.HttpOverrides;
using MongoDB.Driver;
using MyTelegram.EventBus.RabbitMQ.Extensions;
using MyTelegram.GatewayServer.Middlewares;
using MyTelegram.LayerTranscoding.MtProto;
using MyTelegram.LayerTranscoding.Schema;

Console.Title = "MyTelegram gateway server";

Log.Logger = new LoggerConfiguration()
    .Enrich.FromLogContext()
    .WriteTo.Async(c => c.Console(theme: AnsiConsoleTheme.Code))
    .WriteTo.Async(c => c.File("Logs/startup-log.txt"))
    .CreateLogger();

Log.Information("{Info} {Version}", "MyTelegram Gateway Server", typeof(Program).Assembly.GetName().Version);
Log.Information("{Description} {Url}", "For more information, please visit", "https://github.com/loyldg/mytelegram");

Log.Information("MyTelegram gateway server starting...");

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseSerilog((context,
    configuration) =>
{
    configuration.ReadFrom.Configuration(context.Configuration);
});
builder.Configuration.AddEnvironmentVariables();
builder.Configuration.AddCommandLine(args);

builder.Services.AddMyTelegramGatewayServer();
builder.Services.AddSingleton<IMessageQueueProcessor<EncryptedMessage>>(sp =>
    new MessageQueueProcessor<EncryptedMessage>(
        sp.GetRequiredService<IDataProcessor<EncryptedMessage>>(),
        sp.GetRequiredService<ILogger<MessageQueueProcessor<EncryptedMessage>>>(),
        maxInFlightItems: 2048));

builder.Services.Configure<EventBusRabbitMqOptions>(builder.Configuration.GetRequiredSection("RabbitMQ:EventBus"));
builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetRequiredSection("RabbitMQ:Connections:Default"));
builder.Services.Configure<MyTelegramGatewayServerOption>(builder.Configuration.GetRequiredSection("App"));

var eventBusOptions = builder.Configuration.GetRequiredSection("RabbitMQ:EventBus").Get<EventBusRabbitMqOptions>();
var rabbitMqOptions = builder.Configuration.GetRequiredSection("RabbitMQ:Connections:Default").Get<RabbitMqOptions>();
if (rabbitMqOptions == null)
{
    Log.Error("RabbitMQ:Connections:Default is null");
    return;
}

if (eventBusOptions == null)
{
    Log.Error("RabbitMQ:EventBus is null");

    return;
}

builder.Services.AddMyTelegramRabbitMqEventBus();
//builder.Services.AddRebusEventBus(options =>
//{
//    options.Transport(t =>
//    {
//        t.UseRabbitMq(
//                $"amqp://{rabbitMqOptions.UserName}:{rabbitMqOptions.Password}@{rabbitMqOptions.HostName}:{rabbitMqOptions.Port}",
//                eventBusOptions.ClientName)
//            .ExchangeNames(eventBusOptions.ExchangeName, eventBusOptions.TopicExchangeName ?? "RebusTopics")
//            ;
//    });

//    options.AddSystemTextJson(jsonOptions =>
//    {
//        jsonOptions.TypeInfoResolverChain.Add(GatewayServerJsonContext.Default);
//    });
//});

var appConfig = builder.Configuration.GetRequiredSection("App").Get<MyTelegramGatewayServerOption>();

if (appConfig == null)
{
    Log.Error("Get app config failed.");
}

// Optional Redis connection for cross-restart auth-key & session-layer caching
var redisConfig = builder.Configuration["Redis:Configuration"];
if (!string.IsNullOrWhiteSpace(redisConfig))
{
    try
    {
        var muxOptions = StackExchange.Redis.ConfigurationOptions.Parse(redisConfig);
        muxOptions.AbortOnConnectFail = false;
        builder.Services.AddSingleton<StackExchange.Redis.IConnectionMultiplexer>(_ => StackExchange.Redis.ConnectionMultiplexer.Connect(muxOptions));
        Log.Information("Gateway Redis layer/auth-key cache configured");
    }
    catch (Exception ex)
    {
        Log.Warning(ex, "Failed to configure Gateway Redis connection; falling back to in-memory/MongoDB");
    }
}

// The gateway requires MongoDB for the revocation filter.
var mongoConn = builder.Configuration.GetConnectionString("Default");
var mongoDbName = appConfig?.ReadModelDatabaseName ?? appConfig?.DatabaseName;
if (!string.IsNullOrWhiteSpace(mongoConn) && !string.IsNullOrWhiteSpace(mongoDbName))
{
    try
    {
        var mongoClient = new MongoClient(mongoConn);
        var mongoDb = mongoClient.GetDatabase(mongoDbName);
        builder.Services.AddSingleton(mongoDb);
        Log.Information("Gateway MongoDB auth-key/layer fallback configured for database {Database}", mongoDbName);
    }
    catch (Exception ex)
    {
        Log.Warning(ex, "Failed to configure Gateway MongoDB connection");
    }
}

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<GatewayKeyGuard>();
builder.Services.AddSingleton<IGatewayKeyGuard>(sp => sp.GetRequiredService<GatewayKeyGuard>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<GatewayKeyGuard>());
builder.Services.AddHostedService<EncryptedDataProcessorBackgroundService>();
builder.Services.AddHostedService<UnencryptedDataProcessorBackgroundService>();
builder.Services.AddHostedService<ClientDisconnectedDataProcessorBackgroundService>();
var allowedOrigins = Environment.GetEnvironmentVariable("ALLOWED_ORIGINS")?.Split(',') 
    ?? new[] { "https://testgram.example.com" };

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(p =>
    {
        p.WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    });
});

builder.Services.AddTransient<WebSocketMiddleware>();
builder.Services.AddTransient<MtProtoHttpMiddleware>();

builder.WebHost.ConfigureKestrel(options =>
{
    if (appConfig != null)
    {
        var logger = options.ApplicationServices.GetRequiredService<ILogger<ProxyProtocol>>();
        foreach (var item in appConfig.Servers)
        {
            if (item.Enabled)
            {
                var ipAddress = string.IsNullOrEmpty(item.Ip)
                    ? item.Ipv6 ? IPAddress.IPv6Any : IPAddress.Any
                    : IPAddress.Parse(item.Ip);
                var iep = new IPEndPoint(ipAddress, item.Port);
                var trustedProxies = item.EnableProxyProtocolV2
                    ? ProxyProtocol.ParseTrustedProxies(item.TrustedProxies, item.Port, logger)
                    : null;

                switch (item.ServerType)
                {
                    case ServerType.Tcp:
                        options.Listen(iep,
                            listenOptions =>
                            {
                                //if (item.MediaOnly)
                                //{
                                //    listenOptions.Use(async (connectionContext, next) =>
                                //    {
                                //        connectionContext.Features.Set(new ConnectionTypeFeature(ConnectionType.Media, item.Id));
                                //        await next();
                                //    });
                                //}

                                listenOptions.Use(async (connectionContext, next) =>
                                {
                                    connectionContext.Features.Set(new ConnectionTypeFeature(item.MediaOnly ? ConnectionType.Media : ConnectionType.Generic, item.Id));
                                    await next();
                                });

                                if (item.EnableProxyProtocolV2)
                                {
                                    listenOptions.Use(async (connectionContext, next) =>
                                    {
                                        await ProxyProtocol.ProcessAsync(connectionContext, next, logger, trustedProxies);
                                    });
                                }

                                listenOptions
                                    //.UseConnectionLogging()
                                    .UseConnectionHandler<MtpConnectionHandler>()
                                    ;
                            });

                        break;

                    case ServerType.Http:
                        options.Listen(iep,
                            listenOptions =>
                            {
                                //if (item.MediaOnly)
                                //{
                                //    listenOptions.Use(async (connectionContext, next) =>
                                //    {
                                //        connectionContext.Features.Set(new ConnectionTypeFeature(ConnectionType.Media, item.Id));
                                //        await next();
                                //    });
                                //}
                                listenOptions.Use(async (connectionContext, next) =>
                                    {
                                        connectionContext.Features.Set(new ConnectionTypeFeature(item.MediaOnly ? ConnectionType.Media : ConnectionType.Generic, item.Id));
                                        await next();
                                    });


                                if (item.EnableProxyProtocolV2)
                                {
                                    //listenOptions.UseConnectionHandler<ProxyProtocolHandler>();
                                    listenOptions.Use(async (connectionContext, next) =>
                                    {
                                        await ProxyProtocol.ProcessAsync(connectionContext, next, logger, trustedProxies);
                                    });
                                }

                                if (item.Ssl)
                                {
                                    listenOptions.UseHttps(httpsOptions =>
                                    {
                                        var tlsCertificate = CertificateHelper.CreateX509Certificate(item);
                                        httpsOptions.ServerCertificate = tlsCertificate;
                                    });
                                }
                            });
                        break;
                }

                Log.Information(
                    "{ServerType} server started at:{Address},ssl:{Ssl},enableProxyProtocolV2:{ProxyProtocol},mediaOnly:{MediaOnly}",
                    item.ServerType, iep, item.Ssl, item.EnableProxyProtocolV2, item.MediaOnly);
            }
        }
    }
});
builder.Services.AddConnections();

var app = builder.Build();

var layerProxy = app.Services.GetRequiredService<MtProtoLayerProxy>();
layerProxy.Enabled = appConfig?.LayerTranscoding?.Enabled ?? true;
var layerRegistry = app.Services.GetRequiredService<ITlLayerRegistry>();
Log.Information(
    "Layer transcoding {State}: canonical={CanonicalLayer}, supported={MinLayer}..{MaxLayer} ({Count} exact schemas)",
    layerProxy.Enabled ? "enabled" : "disabled",
    layerRegistry.CanonicalLayer,
    layerRegistry.MinSupportedLayer,
    layerRegistry.MaxSupportedLayer,
    layerRegistry.ExactLayers.Count);

if (appConfig?.UseForwardedHeaders == true)
{
    var forwardedHeadersOptions = new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
    };
    // UseForwardedHeaders is only enabled behind a reverse proxy, which is usually not on the loopback address.
    // By default only loopback proxies are trusted and the real client IP would be ignored.
    forwardedHeadersOptions.KnownIPNetworks.Clear();
    forwardedHeadersOptions.KnownProxies.Clear();
    app.UseForwardedHeaders(forwardedHeadersOptions);
}

app.UseWebSockets();
app.UseRouting();
app.UseCors();
app.UseMiddleware<WebSocketMiddleware>();
app.UseMiddleware<MtProtoHttpMiddleware>();

app.MapGet("/", () => "MTProto Gateway (TCP, WebSocket, HTTP).");


_ = app.RunAsync();
Log.Information("Gateway server running, waiting...");
Thread.Sleep(Timeout.Infinite);
