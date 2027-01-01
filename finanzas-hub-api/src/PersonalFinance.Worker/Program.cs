using PersonalFinance.Infrastructure;
using PersonalFinance.Infrastructure.Observability;
using PersonalFinance.Worker.Jobs.Integrations;
using PersonalFinance.Worker.Jobs.Notifications;
using PersonalFinance.Worker.Jobs.Platform;
using PersonalFinance.Worker.Jobs.Scheduling;

// Everything that runs without a request: scheduled and queued work. Same application as the API, no HTTP.
// Jobs live in Jobs/<Module> and are listed here.
var builder = Host.CreateApplicationBuilder(args);

if (builder.Environment.IsProduction())
{
    ProductionSettings.EnsureValid(builder.Configuration);
}

builder.AddObservability("personal-finance-worker");
builder.Services.AddInfrastructure(builder.Configuration);

builder.Services.AddHostedService<HeartbeatJob>();
builder.Services.AddHostedService<PurgeExpiredIdempotencyKeysJob>();
builder.Services.AddHostedService<SendEmailsJob>();
builder.Services.AddHostedService<SendWhatsAppJob>();
builder.Services.AddHostedService<PurgeNotificationHistoryJob>();
builder.Services.AddHostedService<RunDueOccurrencesJob>();
builder.Services.AddHostedService<SyncBluecoinsJob>();

await builder.Build().RunAsync();
