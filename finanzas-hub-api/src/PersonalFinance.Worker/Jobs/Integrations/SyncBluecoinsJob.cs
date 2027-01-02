using System.Diagnostics;
using PersonalFinance.BuildingBlocks.Application.Messaging;
using PersonalFinance.BuildingBlocks.Application.Security;
using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Infrastructure.Security;
using PersonalFinance.Modules.Integrations.Application;
using PersonalFinance.Modules.Integrations.Domain;

namespace PersonalFinance.Worker.Jobs.Integrations;

/// <summary>
/// Every minute, looks at the folders that are due: those of people who turned it on, each every so often or right
/// after they asked for it. It acts as each person and sees only what is theirs, so finding out that someone did not
/// turn it on is one small query, and Google is not asked. A failure with one does not stop the others.
/// </summary>
internal sealed class SyncBluecoinsJob(IServiceScopeFactory scopeFactory, ILogger<SyncBluecoinsJob> logger) : PeriodicJob(scopeFactory, logger)
{
    private readonly IServiceScopeFactory _scopeFactory = scopeFactory;

    /// <summary>How long someone who asks to synchronise now may wait. Whoever is not due costs one query, and Google is not asked.</summary>
    protected override TimeSpan Interval => TimeSpan.FromSeconds(10);

    protected override async Task RunAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var people = await services.GetRequiredService<IQueryHandler<ListBluecoinsPeopleQuery, IReadOnlyList<WorkspaceMembershipInfo>>>()
            .HandleAsync(new ListBluecoinsPeopleQuery(), cancellationToken);
        foreach (var person in people.Value)
        {
            try
            {
                await SyncAsync(person, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                Logger.LogError(exception, "The Bluecoins of user {UserId} in workspace {WorkspaceId} could not be synchronised", person.UserId, person.WorkspaceId);
            }
        }
    }

    /// <summary>Looks, synchronises if there is something new and notes how it went. Each in its own scope: what one undoes does not reach the next.</summary>
    private async Task SyncAsync(WorkspaceMembershipInfo person, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var fetched = await ActAsync(person, services =>
            services.GetRequiredService<IQueryHandler<FetchBluecoinsCopyQuery, BluecoinsFetch?>>().HandleAsync(new FetchBluecoinsCopyQuery(), cancellationToken));
        if (fetched is not { IsSuccess: true, Value: { } fetch })
        {
            // Not connected, turned off or not its time yet.
            return;
        }

        Result<BluecoinsSyncResponse>? synced = null;
        if (fetch is { Content: { } content, Copy: { } copy })
        {
            synced = await TrySyncAsync(person, services => services.GetRequiredService<ICommandHandler<SyncBluecoinsCommand, BluecoinsSyncResponse>>().HandleAsync(
                new SyncBluecoinsCommand(content, copy.ModifiedAt, fetch.Matches, fetch.ConfirmedRemovals, Guid.NewGuid().ToString()), cancellationToken));
        }

        var noted = await ActAsync(person, services => services.GetRequiredService<ICommandHandler<RecordBluecoinsCheckCommand, BluecoinsCheck>>().HandleAsync(
            new RecordBluecoinsCheckCommand(
                fetch with { Content = null }, synced is { IsSuccess: true } ? synced.Value : null, synced is { IsFailure: true } ? synced.Error : null),
            cancellationToken));
        var isNews = synced is not null || (noted.IsSuccess && noted.Value != BluecoinsCheck.Unchanged);
        if (isNews && Logger.IsEnabled(LogLevel.Information))
        {
            var counts = synced is { IsSuccess: true } ? synced.Value.Counts : null;
            Logger.LogInformation(
                "Bluecoins of user {UserId}: {Outcome} in {ElapsedMs:F0} ms; {New} new, {Edited} edited, {Voided} voided, {Pending} pending", person.UserId,
                noted.IsSuccess ? noted.Value.ToString() : noted.Error.Code, Stopwatch.GetElapsedTime(started).TotalMilliseconds, counts?.New, counts?.Edited, counts?.Voided, counts?.Pending);
        }

        // After bringing what the phone had, and never before: writing goes on top of it.
        await WriteAsync(person, cancellationToken);
    }

    /// <summary>Writes in their Bluecoins what they registered here, if they turned that on. Like before, each step in its own scope.</summary>
    private async Task WriteAsync(WorkspaceMembershipInfo person, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var draft = await ActAsync(person, services =>
            services.GetRequiredService<IQueryHandler<DraftBluecoinsCopyQuery, BluecoinsDraft?>>().HandleAsync(new DraftBluecoinsCopyQuery(), cancellationToken));
        if (draft is { IsSuccess: true, Value: null })
        {
            return;
        }

        var packed = draft.IsFailure ? draft.Error : await ActAsync(person, services =>
            services.GetRequiredService<ICommandHandler<PackBluecoinsCopyCommand, BluecoinsParcel?>>().HandleAsync(new PackBluecoinsCopyCommand(draft.Value!), cancellationToken));
        if (packed is { IsSuccess: true, Value: null })
        {
            return;
        }

        var left = packed.IsFailure ? packed.Error : await ActAsync(person, services =>
            services.GetRequiredService<IQueryHandler<SendBluecoinsParcelQuery, BluecoinsCopyInfo>>().HandleAsync(new SendBluecoinsParcelQuery(packed.Value!), cancellationToken));
        var noted = await ActAsync(person, services => services.GetRequiredService<ICommandHandler<RecordBluecoinsWriteCommand, BluecoinsWrite>>().HandleAsync(
            new RecordBluecoinsWriteCommand(packed.IsSuccess ? packed.Value : null, left.IsSuccess ? left.Value : null, left.IsFailure ? left.Error : null), cancellationToken));
        if (Logger.IsEnabled(LogLevel.Information))
        {
            Logger.LogInformation(
                "Bluecoins of user {UserId}: writing {Count} ended as {Outcome} in {ElapsedMs:F0} ms", person.UserId, packed.IsSuccess ? packed.Value!.LinkIds.Count : 0,
                noted.IsSuccess ? noted.Value.ToString() : noted.Error.Code, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    /// <summary>A fault is noted like any failure of the moment, so that it is tried again later and not every minute.</summary>
    private async Task<Result<BluecoinsSyncResponse>> TrySyncAsync(WorkspaceMembershipInfo person, Func<IServiceProvider, Task<Result<BluecoinsSyncResponse>>> sync)
    {
        try
        {
            return await ActAsync(person, sync);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Logger.LogError(exception, "Synchronising the Bluecoins of user {UserId} failed", person.UserId);
            return Error.BusinessRule("bluecoins.sync_failed", "The synchronisation failed.");
        }
    }

    private async Task<T> ActAsync<T>(WorkspaceMembershipInfo person, Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var actor = scope.ServiceProvider.GetRequiredService<IActorContextInitializer>();
        actor.ActAs(person.UserId, ActorType.System, "Worker");
        actor.EnterWorkspace(person);
        return await action(scope.ServiceProvider);
    }
}
