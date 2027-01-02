using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using PersonalFinance.BuildingBlocks.Application.Abstractions;
using PersonalFinance.BuildingBlocks.Application.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using PersonalFinance.Infrastructure.Audit;
using PersonalFinance.Infrastructure.Bluecoins;
using PersonalFinance.Infrastructure.Email;
using PersonalFinance.Infrastructure.Spreadsheets;
using PersonalFinance.Infrastructure.WhatsApp;
using PersonalFinance.Infrastructure.Messaging;
using PersonalFinance.Modules.Budgets.Application.Abstractions;
using PersonalFinance.Modules.Categories.Application.Abstractions;
using PersonalFinance.Modules.Goals.Application.Abstractions;
using PersonalFinance.Modules.Identity.Application.Abstractions;
using PersonalFinance.Modules.Identity.Application.Register;
using PersonalFinance.Modules.Ledger.Application.Abstractions;
using PersonalFinance.Modules.Notifications.Application.Abstractions;
using PersonalFinance.Modules.Scheduling.Application.Abstractions;
using PersonalFinance.Modules.SharedExpenses.Application.Abstractions;
using PersonalFinance.Modules.Integrations.Application;
using PersonalFinance.Modules.Integrations.Application.Abstractions;
using PersonalFinance.Modules.Investments.Application.Abstractions;
using PersonalFinance.Modules.Identity.Domain;
using PersonalFinance.Modules.Reporting.Application.Dashboard;
using PersonalFinance.Modules.Workspaces.Application.Abstractions;
using PersonalFinance.Infrastructure.Observability;
using PersonalFinance.Infrastructure.Persistence;
using PersonalFinance.Infrastructure.Security;

namespace PersonalFinance.Infrastructure;

internal sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

public static class DependencyInjection
{
    public const string ConnectionStringName = "PersonalFinance";
    private const string MigrationsHistoryTable = "__ef_migrations_history";

    /// <summary>
    /// Everything below the hosts: the database, the command pipeline, the audit trail, the actor context and
    /// the modules. The API and the Worker both call it, so they always run the same application.
    /// </summary>
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(provider =>
        {
            var connectionString = configuration.GetConnectionString(ConnectionStringName);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException(
                    $"ConnectionStrings:{ConnectionStringName} is not configured. Set it with 'dotnet user-secrets' or the ConnectionStrings__{ConnectionStringName} environment variable.");
            }

            var builder = new NpgsqlDataSourceBuilder(connectionString);

            // No Kerberos: without this Npgsql first tries GSS encryption and logs a missing libgssapi in the container.
            builder.ConnectionStringBuilder.GssEncryptionMode = GssEncryptionMode.Disable;
            return builder.UseLoggerFactory(provider.GetRequiredService<ILoggerFactory>()).Build();
        });

        // An aggregate brings all its owned collections (members, expenses, shares, settlements…). In one query
        // their rows multiply; one query per collection keeps the result the size of the data.
        services.AddDbContext<AppDbContext>((provider, options) => options
            .UseNpgsql(
                provider.GetRequiredService<NpgsqlDataSource>(),
                npgsql => npgsql.MigrationsHistoryTable(MigrationsHistoryTable, Schemas.Platform).UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery))
            .UseSnakeCaseNamingConvention());

        services.AddScoped<ActorContext>();
        services.AddScoped<ICurrentUser>(provider => provider.GetRequiredService<ActorContext>());
        services.AddScoped<IWorkspaceContext>(provider => provider.GetRequiredService<ActorContext>());
        services.AddScoped<IBook>(provider => provider.GetRequiredService<ActorContext>());
        services.AddScoped<IActorContextInitializer>(provider => provider.GetRequiredService<ActorContext>());
        services.AddScoped<CorrelationContext>();

        services.AddSingleton<IClock, SystemClock>();
        services.AddScoped<IAuditLog, AuditLogWriter>();
        services.AddScoped<IRowLock, RowLock>();
        services.AddScoped<DomainEventDispatcher>();
        services.AddScoped<RealtimeBuffer>();
        services.AddScoped<IRealtimeNotifier>(provider => provider.GetRequiredService<RealtimeBuffer>());
        services.TryAddSingleton<IRealtimeTransport, NoRealtimeTransport>();
        services.AddScoped<IIdempotencyKeyCleanup, IdempotencyKeyCleanup>();

        services.Configure<EmailOptions>(configuration.GetSection(EmailOptions.SectionName));
        services.Configure<FrontendOptions>(configuration.GetSection(FrontendOptions.SectionName));
        services.AddSingleton<IAppLinks, AppLinks>();
        services.AddScoped<IEmailSender, EmailQueue>();
        services.AddScoped<IEmailDispatcher, EmailDispatcher>();
        services.AddSingleton<ISpreadsheets, ClosedXmlSpreadsheets>();
        services.AddSingleton<IBluecoinsBackups, SqliteBluecoinsBackups>();
        services.AddSingleton<IBluecoinsWriter, SqliteBluecoinsWriter>();
        services.AddSingleton(new BluecoinsWritingLimits(
            Math.Max(configuration.GetValue("Bluecoins:MaxWrites", 50), 1), TimeSpan.FromSeconds(Math.Max(configuration.GetValue("Bluecoins:QuietSeconds", 120), 0))));
        services.AddSingleton(new BluecoinsLimits(configuration.GetValue("Bluecoins:MaxRemovals", 20), configuration.GetValue("Bluecoins:MaxRemovalPercent", 5)));
        services.AddSingleton(new BluecoinsSchedule(
            TimeSpan.FromMinutes(Math.Max(configuration.GetValue("Bluecoins:CheckMinutes", 30), 1)), TimeSpan.FromHours(Math.Max(configuration.GetValue("Bluecoins:StaleHours", 48), 1))));
        services.AddSingleton(GoogleServiceAccount.From(configuration));
        services.AddSingleton<GoogleAccessTokens>();
        services.AddHttpClient<IBluecoinsDrive, GoogleBluecoinsDrive>(GoogleBluecoinsDrive.Configure).RemoveAllLoggers();

        // Accounts are created from invitations unless the installation is opened on purpose.
        services.AddSingleton(new RegistrationPolicy(configuration.GetValue("Auth:OpenRegistration", false)));
        services.AddMemoryCache();

        services.Configure<WhatsAppOptions>(configuration.GetSection(WhatsAppOptions.SectionName));
        services.AddSingleton<IWhatsAppSetup, WhatsAppSetup>();
        services.AddHttpClient<IWhatsAppSender, WhatsAppSender>((provider, client) =>
            client.BaseAddress = new Uri(provider.GetRequiredService<IOptions<WhatsAppOptions>>().Value.GraphApiBase));
        services.AddScoped<IDeliveryDispatcher, DeliveryDispatcher>();

        AddIdentity(services);

        // Modules. Adding one takes two lines: its services and handlers, and the tables it may see.
        services.AddModule(typeof(IIdentityDb).Assembly);
        services.AddScoped<IIdentityDb>(provider => provider.GetRequiredService<AppDbContext>());

        services.AddModule(typeof(IWorkspacesDb).Assembly);
        services.AddScoped<IWorkspacesDb>(provider => provider.GetRequiredService<AppDbContext>());

        services.AddModule(typeof(ICategoriesDb).Assembly);
        services.AddScoped<ICategoriesDb>(provider => provider.GetRequiredService<AppDbContext>());

        services.AddModule(typeof(INotificationsDb).Assembly);
        services.AddScoped<INotificationsDb>(provider => provider.GetRequiredService<AppDbContext>());

        services.AddModule(typeof(ILedgerDb).Assembly);
        services.AddScoped<ILedgerDb>(provider => provider.GetRequiredService<AppDbContext>());

        services.AddModule(typeof(IBudgetsDb).Assembly);
        services.AddScoped<IBudgetsDb>(provider => provider.GetRequiredService<AppDbContext>());

        services.AddModule(typeof(ISchedulingDb).Assembly);
        services.AddScoped<ISchedulingDb>(provider => provider.GetRequiredService<AppDbContext>());

        services.AddModule(typeof(IGoalsDb).Assembly);
        services.AddScoped<IGoalsDb>(provider => provider.GetRequiredService<AppDbContext>());

        services.AddModule(typeof(ISharedExpensesDb).Assembly);
        services.AddScoped<ISharedExpensesDb>(provider => provider.GetRequiredService<AppDbContext>());
        services.AddModule(typeof(IIntegrationsDb).Assembly);
        services.AddScoped<IIntegrationsDb>(provider => provider.GetRequiredService<AppDbContext>());

        services.AddModule(typeof(IInvestmentsDb).Assembly);
        services.AddScoped<IInvestmentsDb>(provider => provider.GetRequiredService<AppDbContext>());

        // Reporting has no tables: it reads the other modules through their contracts.
        services.AddModule(typeof(GetDashboardQuery).Assembly);

        return services;
    }

    /// <summary>
    /// ASP.NET Core Identity with its standard store on the application's context: password hashing, lockout
    /// and the tokens of the confirmation and recovery emails. The session cookie itself belongs to the API.
    /// </summary>
    private static void AddIdentity(IServiceCollection services)
    {
        services.AddIdentityCore<User>(options =>
            {
                options.User.RequireUniqueEmail = true;
                options.Password.RequiredLength = 12;
                options.Password.RequireDigit = true;
                options.Password.RequireNonAlphanumeric = true;
                options.Password.RequireLowercase = true;
                options.Password.RequireUppercase = false;
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
            })
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();

        // In the database so that a redeploy does not sign everyone out or invalidate the links already emailed.
        services.AddDataProtection().SetApplicationName("PersonalHub").PersistKeysToDbContext<AppDbContext>();
    }

    /// <summary>Applies the pending migrations. Run before the application starts serving, never by two processes at once.</summary>
    public static async Task MigrateDatabaseAsync(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken)).ToList();
        if (pending.Count == 0)
        {
            return;
        }

        scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("PersonalFinance.Migrations").LogInformation("Applying {Count} migration(s)", pending.Count);
        await db.Database.MigrateAsync(cancellationToken);
    }
}
