using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using MyTelegram.Caching.Redis;
using MyTelegram.Domain.Aggregates.Device;
using MyTelegram.EventBus.RabbitMQ;
using MyTelegram.EventBus.RabbitMQ.Extensions;
using MyTelegram.Messenger;
using MyTelegram.Messenger.Services.Email;
using MyTelegram.Messenger.CommandServer.BackgroundServices;
using MyTelegram.Messenger.CommandServer.Extensions;
using MyTelegram.Messenger.Services.HistoryTTL;
using MyTelegram.Messenger.Services.Fragment;
using MyTelegram.Messenger.Services.Impl;
using Serilog;
using Serilog.Sinks.SystemConsole.Themes;
using MyTelegramConsts = MyTelegram.MyTelegramConsts;

// Offline registry maintenance needs only MongoDB. Never initialize or run a service host.
var configuration = new ConfigurationBuilder().AddEnvironmentVariables().AddCommandLine(args).Build();
var recovery = configuration.GetSection("IncidentPaidMessages");
if (recovery.Exists())
{
    return await MyTelegram.Messenger.CommandServer.Maintenance.IncidentPaidMessagesCommand.RunAsync(recovery);
}
var maintenance = configuration.GetSection(MyTelegram.Messenger.CommandServer.Maintenance.AuthKeyOwnerRegistryMigrationCommand.SectionName);
if (maintenance.Exists())
{
    return await MyTelegram.Messenger.CommandServer.Maintenance.AuthKeyOwnerRegistryMigrationCommand.RunAsync(maintenance);
}

Console.Title = $"MyTelegram messenger command server (layer {MyTelegramConsts.Layer})";

Log.Logger = new LoggerConfiguration()
    .Enrich.FromLogContext()
    .WriteTo.Async(c => c.Console(theme: AnsiConsoleTheme.Code))
    .WriteTo.Async(c => c.File("Logs/startup-log.txt"))
    .CreateLogger();

Log.Information("{Info} {Version}", "MyTelegram messenger command server", typeof(Program).Assembly.GetName().Version);
Log.Information("{Description} {Url}",
    "For more information, please visit",
    MyTelegramConsts.RepositoryUrl);

Log.Information("MyTelegram messenger command server(API layer={Layer}) starting...",
    MyTelegramConsts.Layer);

AppDomain.CurrentDomain.UnhandledException += (_,
    e) =>
{
    Log.Error(e.ExceptionObject.ToString() ?? "UnhandledException");
};
TaskScheduler.UnobservedTaskException += (_,
    e) =>
{
    Log.Error(e.Exception.ToString());
};
var builder = Host.CreateDefaultBuilder(args);
//builder.UseAutofac();
builder.UseSerilog((context,
    configuration) =>
{
    configuration.ReadFrom.Configuration(context.Configuration);
});

builder.ConfigureHostOptions(options =>
{
    options.ServicesStopConcurrently = true;
});

builder.ConfigureAppConfiguration(options =>
{
    var configFile = Environment.GetEnvironmentVariable("MYTELEGRAM_CONFIG");
    if (!string.IsNullOrEmpty(configFile) && File.Exists(configFile))
    {
        options.AddJsonFile(configFile, optional: false, reloadOnChange: true);
    }

    options.AddEnvironmentVariables();
    options.AddCommandLine(args);
});
builder.ConfigureServices((ctx,
    services) =>
{
    services.AddOptions<MyTelegramMessengerServerOptions>()
        .Bind(ctx.Configuration.GetRequiredSection("App"))
        .ValidateDataAnnotations()
        .ValidateOnStart()
        ;

    services.Configure<EmailSenderOptions>(ctx.Configuration.GetRequiredSection("EmailSenderOptions"));
    var appConfig = ctx.Configuration.GetRequiredSection("App").Get<MyTelegramMessengerServerOptions>();

    services.Configure<EventBusRabbitMqOptions>(ctx.Configuration.GetRequiredSection("RabbitMQ:EventBus"));
    services.Configure<RabbitMqOptions>(ctx.Configuration.GetRequiredSection("RabbitMQ:Connections:Default"));

    // Verification codes reach the Telegram delivery bot through a queue, not an HTTP call.
    services.Configure<MyTelegram.Services.Services.BotCodeQueueOptions>(
        ctx.Configuration.GetSection("TelegramBotSms"));

    // Register Premium & Takeout options
    services.Configure<MyTelegram.Messenger.Options.PremiumOptions>(
        ctx.Configuration.GetSection(MyTelegram.Messenger.Options.PremiumOptions.SectionName));
    services.Configure<MyTelegram.Messenger.Options.TakeoutOptions>(
        ctx.Configuration.GetSection(MyTelegram.Messenger.Options.TakeoutOptions.SectionName));
    services.AddTrack1AuthOptions(ctx.Configuration);
    services.AddTrack2Services(ctx.Configuration);
    services.AddTrack3Options(ctx.Configuration);

    //services.AddMyTelegramRabbitMqEventBus();

    var eventBusOptions = ctx.Configuration.GetRequiredSection("RabbitMQ:EventBus").Get<EventBusRabbitMqOptions>();
    var rabbitMqOptions = ctx.Configuration.GetRequiredSection("RabbitMQ:Connections:Default").Get<RabbitMqOptions>();

    services.AddMyTelegramRabbitMqEventBus();
    //services.AddRebusEventBus(options =>
    //{
    //    options.Transport(t =>
    //    {
    //        t.UseRabbitMq(
    //                $"amqp://{rabbitMqOptions!.UserName}:{rabbitMqOptions.Password}@{rabbitMqOptions.HostName}:{rabbitMqOptions.Port}",
    //                eventBusOptions!.ClientName)
    //            .ExchangeNames(eventBusOptions.ExchangeName, eventBusOptions.TopicExchangeName ?? "RebusTopics")
    //            ;
    //    });
    //    options.AddSystemTextJson(jsonOptions =>
    //    {
    //        jsonOptions.TypeInfoResolverChain.Add(MyJsonSerializeContext.Default);
    //        jsonOptions.TypeInfoResolverChain.Add(MyMessengerJsonContext.Default);
    //    });
    //});

    services.AddMyTelegramMessengerCommandServer(options =>
    {
        options.AddDefaults(Assembly.GetEntryAssembly());
    });

    services.AddMyTelegramStackExchangeRedisCache(options =>
    {
        options.Configuration = ctx.Configuration.GetValue<string>("Redis:Configuration");
    });
    services.AddSingleton<StackExchange.Redis.IConnectionMultiplexer>(_ =>
        StackExchange.Redis.ConnectionMultiplexer.Connect(
            ctx.Configuration.GetValue<string>("Redis:Configuration")!));

    services.AddHostedService<MyTelegramCommandServerBackgroundService>();
    services.AddHostedService<TwoFactorRecoveryNotifications>();
    services.AddHostedService<MyTelegramInvokeAfterMsgProcessorBackgroundService>();

    services.AddHostedService<MessageQueueDataProcessorBackgroundService<MessengerCommandDataReceivedEvent>>();
    services.AddHostedService<MessageQueueDataProcessorBackgroundService<NewDeviceCreatedEvent>>();
    services.AddHostedService<MessageQueueDataProcessorBackgroundService<ISessionMessage>>();
    services.AddHostedService<MessageAutoDeleteService>();
    services.AddHostedService<EmojiStatusExpirationService>();
    services.AddHostedService<FragmentCollectibleAssignmentService>();
    services.AddHostedService<MyTelegram.Messenger.Services.Wallets.WalletMigration>();
    services.AddHostedService<MyTelegram.Messenger.Services.Wallets.WalletConfirmations>();
    services.AddHostedService<MyTelegram.Messenger.Services.PeerBadges.PeerBadgeAssignmentService>();
    services.AddHostedService<MessageQueueDataProcessorBackgroundService<IDomainEvent>>();
    services.AddHostedService<QueuedCommandExecutorBackgroundService<DeviceAggregate, DeviceId>>();
    services.AddHostedService<QueuedCommandExecutorBackgroundService<PtsAggregate, PtsId>>();
    services.AddHostedService<QueuedCommandExecutorBackgroundService<MessageTokenAggregate, MessageTokenId>>();
    services.AddHostedService<GiveawayProcessorBackgroundService>();
    services.AddHostedService<ChannelViewsBackgroundService>();
    services.AddHostedService<StoryArchiveBackgroundService>();
    services.AddHostedService<PollAutoCloseBackgroundService>();
    services.AddHostedService<SuggestedPostSettlementBackgroundService>();
    services.AddHostedService<StarsSubscriptionRenewalBackgroundService>();
    services.AddHostedService<StarGiftOfferExpiryBackgroundService>();
    services.AddHostedService<MyTelegram.Messenger.Services.StarGifts.GiftChainWorker>();
    services.AddHostedService<PremiumExpiryBackgroundService>();
    services.AddHostedService<BoostAnnouncementBackgroundService>();
    services.AddHostedService<BoostExpiryBackgroundService>();
    services.AddSingleton<MyTelegram.Messenger.Services.Phone.CallSessionExpiryService>();
    services.AddHostedService<CallSessionExpiryBackgroundService>();
    services.AddSingleton<MyTelegram.Messenger.Services.Phone.ScheduledGroupCallService>();
    services.AddHostedService<ScheduledGroupCallBackgroundService>();
    services.AddHostedService<AccountDeletionBackgroundService>();
    services.AddTrack1CommandServerHostedServices();
    services.AddHostedService<MyTelegram.Messenger.Services.ScheduledMessageSender>();
    services.AddHostedService<MyTelegram.Messenger.Services.VideoProcessing.VideoProcessingBackgroundService>();
    services.AddHostedService<MyTelegram.Messenger.Services.HistoryImport.HistoryImportBackgroundService>();
    services.AddHostedService<MyTelegram.Messenger.Services.Transcription.TranscriptionBackgroundService>();
    services.AddHostedService<MyTelegram.Messenger.Services.AdminLog.AdminLogIndexInitializer>();
    services.AddHostedService<MyTelegram.Messenger.Services.ApiApps.ApiAppBootstrapHostedService>();
    services.AddAntiSpamServices(ctx.Configuration);
    services.AddHostedService(sp => sp.GetRequiredService<MyTelegram.Messenger.Services.Mentions.MentionReadIntentService>());
    services.AddHostedService(sp => sp.GetRequiredService<MyTelegram.Messenger.Services.AntiSpam.AntiSpamMentionRecountService>());
    services.AddHostedService<MyTelegram.Messenger.Services.AntiSpam.AntiSpamWorker>();
    services.AddHostedService<MyTelegram.Messenger.CommandServer.Maintenance.BusinessProfileLegacyMigrator>();

    services.Configure<HostOptions>(options =>
    {
        options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
    });
});


var app = builder.Build();

var incidentTwoFactor = app.Services.GetRequiredService<IConfiguration>().GetSection("IncidentTwoFactor");
if (incidentTwoFactor.Exists())
{
    var result = await MyTelegram.Messenger.CommandServer.Maintenance.IncidentAccountCommand.RunTwoFactorAsync(
        app.Services, incidentTwoFactor);
    await Log.CloseAndFlushAsync();
    return result;
}

var incidentPhone = app.Services.GetRequiredService<IConfiguration>().GetSection("IncidentPhone");
if (incidentPhone.Exists())
{
    var result = await MyTelegram.Messenger.CommandServer.Maintenance.IncidentAccountCommand.RunPhoneAsync(
        app.Services, incidentPhone);
    await Log.CloseAndFlushAsync();
    return result;
}

var incidentHistory = app.Services.GetRequiredService<IConfiguration>().GetSection("IncidentHistory");
if (incidentHistory.Exists())
{
    var result = await MyTelegram.Messenger.CommandServer.Maintenance.IncidentHistoryCommand.RunAsync(
        app.Services, incidentHistory);
    await Log.CloseAndFlushAsync();
    return result;
}

var incidentPush = app.Services.GetRequiredService<IConfiguration>().GetSection("IncidentPush");
if (incidentPush.Exists())
{
    var result = await MyTelegram.Messenger.CommandServer.Maintenance.IncidentPushCommand.RunAsync(
        app.Services, incidentPush);
    await Log.CloseAndFlushAsync();
    return result;
}

var incidentAccount = app.Services.GetRequiredService<IConfiguration>().GetSection("IncidentAccount");
if (incidentAccount.Exists())
{
    var result = await MyTelegram.Messenger.CommandServer.Maintenance.IncidentAccountCommand.RunAsync(
        app.Services, incidentAccount);
    await Log.CloseAndFlushAsync();
    return result;
}

var incidentSession = app.Services.GetRequiredService<IConfiguration>().GetSection("IncidentSession");
if (incidentSession.Exists())
{
    var result = await MyTelegram.Messenger.CommandServer.Maintenance.IncidentSessionCommand.RunAsync(
        app.Services, incidentSession);
    await Log.CloseAndFlushAsync();
    return result;
}

var channelPtsMigration = app.Services.GetRequiredService<IConfiguration>()
    .GetSection(MyTelegram.Messenger.CommandServer.Maintenance.ChannelPtsMigrationCommand.SectionName);
if (channelPtsMigration.Exists())
{
    // An offline maintenance run must never also start serving traffic.
    var exitCode = await MyTelegram.Messenger.CommandServer.Maintenance.ChannelPtsMigrationCommand.RunAsync(app.Services,
        channelPtsMigration);
    await Log.CloseAndFlushAsync();
    return exitCode;
}

Log.Information("Messenger command server starting RunAsync...");
_ = app.RunAsync();
Log.Information("Messenger command server running, waiting...");
Thread.Sleep(Timeout.Infinite);
return 0;
