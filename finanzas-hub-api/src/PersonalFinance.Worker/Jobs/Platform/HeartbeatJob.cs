using System.Globalization;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using PersonalFinance.Infrastructure.Observability;

namespace PersonalFinance.Worker.Jobs.Platform;

/// <summary>
/// Touches a file while the Worker is ready, by the same checks as the API's <c>/health/ready</c>: the database answers
/// and has every migration. The image's health check reads the file's age. Only this job touches it: another one
/// may succeed without going near the database (sending WhatsApp messages does while the channel is off).
/// </summary>
internal sealed class HeartbeatJob(IServiceScopeFactory scopeFactory, ILogger<HeartbeatJob> logger) : PeriodicJob(scopeFactory, logger)
{
    private static readonly string HeartbeatFile = Path.Combine(Path.GetTempPath(), "personal-hub-worker.alive");

    protected override TimeSpan Interval => TimeSpan.FromMinutes(1);

    protected override async Task RunAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var report = await services.GetRequiredService<HealthCheckService>()
            .CheckHealthAsync(check => check.Tags.Contains(ObservabilityExtensions.ReadyTag), cancellationToken);
        if (report.Status != HealthStatus.Healthy)
        {
            // The health check service has already logged which check failed and why.
            Logger.LogWarning("The Worker is not ready, so its heartbeat stops");
            return;
        }

        await File.WriteAllTextAsync(HeartbeatFile, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture), cancellationToken);
    }
}
