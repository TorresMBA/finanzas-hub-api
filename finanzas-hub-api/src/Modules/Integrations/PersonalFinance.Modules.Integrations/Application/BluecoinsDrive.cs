using System.Globalization;
using Microsoft.EntityFrameworkCore;
using PersonalFinance.BuildingBlocks.Application.Abstractions;
using PersonalFinance.BuildingBlocks.Application.Messaging;
using PersonalFinance.BuildingBlocks.Application.Security;
using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Integrations.Application.Abstractions;
using PersonalFinance.Modules.Integrations.Domain;
using PersonalFinance.Modules.Notifications.Contracts;

namespace PersonalFinance.Modules.Integrations.Application;

/// <summary>How often a folder is looked at, and after how long without a new copy the person is told. From the configuration.</summary>
public sealed record BluecoinsSchedule(TimeSpan Interval, TimeSpan StaleAfter);

/// <param name="IsAvailable">Whether this installation can read Google Drive at all.</param>
/// <param name="ReaderEmail">Who to share the folder with, as a reader.</param>
/// <param name="FolderId">Null until a folder is given.</param>
/// <param name="Code">The name of the empty folder to create inside, which shows it is theirs.</param>
/// <param name="IsVerified">Whether that was seen.</param>
/// <param name="IsStarted">Whether the person already said to go ahead. Until then nothing is brought on its own.</param>
/// <param name="IsRequested">It was asked for and has not been done yet.</param>
/// <param name="CopyAt">When the copy of the last look was made.</param>
/// <param name="SyncedAt">When something was last brought.</param>
/// <param name="Waiting">Movements left for the person to look at.</param>
/// <param name="IsWriting">Whether what is registered here is also written in Bluecoins.</param>
/// <param name="LastWrite">How the last attempt to write ended.</param>
/// <param name="WrittenAt">When something was last written.</param>
public sealed record BluecoinsConnectionResponse(
    bool IsAvailable, string? ReaderEmail, bool IsEnabled, string? FolderId, string? Code, bool IsVerified, bool IsStarted, bool IsRequested, BluecoinsCheck? LastCheck,
    DateTimeOffset? CheckedAt, DateTimeOffset? CopyAt, DateTimeOffset? SyncedAt, int Waiting, bool IsWriting, BluecoinsWrite? LastWrite,
    DateTimeOffset? WrittenAt);

/// <summary>The connection of the current person, as the page shows it.</summary>
internal sealed class BluecoinsConnectionReader(IIntegrationsDb db, IBluecoinsDrive drive)
{
    public static readonly Error NotOffered = Error.BusinessRule("bluecoins.drive_not_configured", "This installation is not connected to Google Drive.");

    public static readonly Error CodeNotFound = Error.BusinessRule(
        "bluecoins.code_not_found", "The folder with the code is not inside yet. Create it and try again in a few seconds.");

    public static readonly Error NoCopy = Error.BusinessRule("bluecoins.copy_not_found", "The folder does not have the copy Bluecoins synchronises.");

    public Task<BluecoinsConnection?> FindAsync(CancellationToken cancellationToken) => db.BluecoinsConnections.SingleOrDefaultAsync(cancellationToken);

    public async Task<BluecoinsConnectionResponse> DescribeAsync(BluecoinsConnection? connection, CancellationToken cancellationToken)
    {
        var syncedAt = await db.BluecoinsSyncs.AsNoTracking().Select(sync => sync.SyncedAt).SingleOrDefaultAsync(cancellationToken);
        return new BluecoinsConnectionResponse(
            drive.ReaderEmail is not null, drive.ReaderEmail, connection?.IsEnabled ?? false, connection?.FolderId, connection?.Code, connection?.VerifiedAt is not null,
            connection?.StartedAt is not null, connection?.RequestedAt is not null, connection?.LastCheck, connection?.CheckedAt, connection?.CopyAt, syncedAt,
            connection?.Waiting ?? 0, connection?.WritesSince is not null, connection?.LastWrite, connection?.WrittenAt);
    }

    /// <summary>The connection, when its folder was shown to be of the person.</summary>
    public async Task<Result<BluecoinsConnection>> ConnectedAsync(CancellationToken cancellationToken)
    {
        if (drive.ReaderEmail is null)
        {
            return NotOffered;
        }

        return await FindAsync(cancellationToken) is { VerifiedAt: not null } connection ? connection : BluecoinsConnection.NotVerified;
    }
}

public sealed record GetBluecoinsConnectionQuery : IQuery<BluecoinsConnectionResponse>;

internal sealed class GetBluecoinsConnectionHandler(BluecoinsConnectionReader reader) : IQueryHandler<GetBluecoinsConnectionQuery, BluecoinsConnectionResponse>
{
    public async Task<Result<BluecoinsConnectionResponse>> HandleAsync(GetBluecoinsConnectionQuery query, CancellationToken cancellationToken) =>
        await reader.DescribeAsync(await reader.FindAsync(cancellationToken), cancellationToken);
}

/// <summary>Turns it on with a folder, or moves to another: one of another account of Google is just another folder.</summary>
/// <param name="Folder">Its address in the browser, or its id.</param>
public sealed record ConnectBluecoinsCommand(string? Folder) : ICommand<BluecoinsConnectionResponse>;

internal sealed class ConnectBluecoinsHandler(
    IIntegrationsDb db, ImportReader imports, BluecoinsConnectionReader reader, BluecoinsOutgoing outgoing, IBluecoinsDrive drive, IAuditLog audit)
    : ICommandHandler<ConnectBluecoinsCommand, BluecoinsConnectionResponse>
{
    public async Task<Result<BluecoinsConnectionResponse>> HandleAsync(ConnectBluecoinsCommand command, CancellationToken cancellationToken)
    {
        if (imports.Owner is not (var workspaceId, var userId))
        {
            return ImportErrors.Unauthenticated;
        }

        if (drive.ReaderEmail is null)
        {
            return BluecoinsConnectionReader.NotOffered;
        }

        var existing = await reader.FindAsync(cancellationToken);
        var connection = existing ?? BluecoinsConnection.Start(workspaceId, userId);
        var connected = connection.Connect(command.Folder);
        if (connected.IsFailure)
        {
            return connected.Error;
        }

        if (existing is null)
        {
            db.BluecoinsConnections.Add(connection);
        }
        else if (connection.WritesSince is null)
        {
            await outgoing.ReleaseUnsentAsync(cancellationToken);
        }

        audit.Record(new AuditEntry("integrations", "bluecoins.folder_set", "bluecoins_connection", connection.Id) { OwnerUserId = userId });
        return await reader.DescribeAsync(connection, cancellationToken);
    }
}

/// <summary>Looks for the folder with the code, which only who can write in the shared folder could have created.</summary>
public sealed record VerifyBluecoinsFolderCommand : ICommand<BluecoinsConnectionResponse>;

internal sealed class VerifyBluecoinsFolderHandler(BluecoinsConnectionReader reader, IBluecoinsDrive drive, IAuditLog audit, IClock clock)
    : ICommandHandler<VerifyBluecoinsFolderCommand, BluecoinsConnectionResponse>
{
    public async Task<Result<BluecoinsConnectionResponse>> HandleAsync(VerifyBluecoinsFolderCommand command, CancellationToken cancellationToken)
    {
        if (drive.ReaderEmail is null)
        {
            return BluecoinsConnectionReader.NotOffered;
        }

        if (await reader.FindAsync(cancellationToken) is not { } connection)
        {
            return BluecoinsConnection.NotVerified;
        }

        if (connection.VerifiedAt is null)
        {
            var found = await drive.HasFolderAsync(connection.FolderId, connection.Code, cancellationToken);
            if (found.IsFailure)
            {
                return found.Error;
            }

            if (!found.Value)
            {
                return BluecoinsConnectionReader.CodeNotFound;
            }

            connection.Verify(clock.UtcNow);
            audit.Record(new AuditEntry("integrations", "bluecoins.folder_verified", "bluecoins_connection", connection.Id) { OwnerUserId = connection.OwnerUserId });
        }

        return await reader.DescribeAsync(connection, cancellationToken);
    }
}

/// <summary>Turns it on or off. Off, the folder is not looked at; what was brought stays.</summary>
public sealed record TurnBluecoinsCommand(bool On) : ICommand<BluecoinsConnectionResponse>;

internal sealed class TurnBluecoinsHandler(BluecoinsConnectionReader reader, IAuditLog audit, IClock clock) : ICommandHandler<TurnBluecoinsCommand, BluecoinsConnectionResponse>
{
    public async Task<Result<BluecoinsConnectionResponse>> HandleAsync(TurnBluecoinsCommand command, CancellationToken cancellationToken)
    {
        if (await reader.FindAsync(cancellationToken) is not { } connection)
        {
            return BluecoinsConnection.NotVerified;
        }

        if (connection.IsEnabled != command.On)
        {
            connection.Turn(command.On, clock.UtcNow);
            audit.Record(new AuditEntry("integrations", command.On ? "bluecoins.turned_on" : "bluecoins.turned_off", "bluecoins_connection", connection.Id)
            {
                OwnerUserId = connection.OwnerUserId
            });
        }

        return await reader.DescribeAsync(connection, cancellationToken);
    }
}

/// <summary>What the copy in the folder would change. It is downloaded, read and forgotten.</summary>
public sealed record PreviewBluecoinsFolderQuery : IQuery<BluecoinsPreviewResponse>;

internal sealed class PreviewBluecoinsFolderHandler(BluecoinsConnectionReader connections, BluecoinsReader reader, IBluecoinsDrive drive)
    : IQueryHandler<PreviewBluecoinsFolderQuery, BluecoinsPreviewResponse>
{
    public async Task<Result<BluecoinsPreviewResponse>> HandleAsync(PreviewBluecoinsFolderQuery query, CancellationToken cancellationToken)
    {
        var connection = await connections.ConnectedAsync(cancellationToken);
        if (connection.IsFailure)
        {
            return connection.Error;
        }

        var file = await drive.FindCopyAsync(connection.Value.FolderId, cancellationToken);
        if (file.IsFailure)
        {
            return file.Error;
        }

        if (file.Value is null)
        {
            return BluecoinsConnectionReader.NoCopy;
        }

        var copy = await drive.DownloadAsync(file.Value, cancellationToken);
        return copy.IsFailure ? copy.Error : await reader.PreviewAsync(copy.Value, cancellationToken);
    }
}

/// <summary>Asks for the synchronisation. The first time it is also the go-ahead to do it on its own from then on.</summary>
public sealed record RequestBluecoinsSyncCommand(BluecoinsMatches Matches, int? ConfirmedRemovals) : ICommand<BluecoinsConnectionResponse>;

internal sealed class RequestBluecoinsSyncHandler(IIntegrationsDb db, BluecoinsConnectionReader reader, IAuditLog audit, IClock clock)
    : ICommandHandler<RequestBluecoinsSyncCommand, BluecoinsConnectionResponse>
{
    public async Task<Result<BluecoinsConnectionResponse>> HandleAsync(RequestBluecoinsSyncCommand command, CancellationToken cancellationToken)
    {
        var connection = await reader.ConnectedAsync(cancellationToken);
        if (connection.IsFailure)
        {
            return connection.Error;
        }

        if (!await db.BluecoinsSyncs.AnyAsync(cancellationToken))
        {
            return BluecoinsSyncErrors.NotConfigured;
        }

        var requested = connection.Value.Request(command.Matches, command.ConfirmedRemovals, clock.UtcNow);
        if (requested.IsFailure)
        {
            return requested.Error;
        }

        audit.Record(new AuditEntry("integrations", "bluecoins.sync_requested", "bluecoins_connection", connection.Value.Id)
        {
            OwnerUserId = connection.Value.OwnerUserId, After = new { command.Matches, command.ConfirmedRemovals }
        });
        return await reader.DescribeAsync(connection.Value, cancellationToken);
    }
}

/// <summary>Who the background process has to act as now, one at a time: those whose folder is due. Nobody when this installation cannot read Google Drive.</summary>
public sealed record ListBluecoinsPeopleQuery : IQuery<IReadOnlyList<WorkspaceMembershipInfo>>;

internal sealed class ListBluecoinsPeopleHandler(IIntegrationsDb db, IBluecoinsDrive drive, IWorkspaceAccess access, IClock clock)
    : IQueryHandler<ListBluecoinsPeopleQuery, IReadOnlyList<WorkspaceMembershipInfo>>
{
    public async Task<Result<IReadOnlyList<WorkspaceMembershipInfo>>> HandleAsync(ListBluecoinsPeopleQuery query, CancellationToken cancellationToken)
    {
        if (drive.ReaderEmail is null)
        {
            return Result.Success<IReadOnlyList<WorkspaceMembershipInfo>>([]);
        }

        // The same as BluecoinsConnection.IsDue, for everybody at once: only whose it is leaves the database.
        var now = clock.UtcNow;
        var due = (await db.BluecoinsConnections.IgnoreQueryFilters().AsNoTracking()
                .Where(connection => connection.IsEnabled && connection.VerifiedAt != null && connection.NextCheckAt <= now)
                .Select(connection => new { connection.WorkspaceId, connection.OwnerUserId }).ToListAsync(cancellationToken))
            .Select(connection => (connection.WorkspaceId, connection.OwnerUserId)).ToHashSet();
        return due.Count == 0
            ? Result.Success<IReadOnlyList<WorkspaceMembershipInfo>>([])
            : (await access.ListBooksAsync(cancellationToken)).Where(book => due.Contains((book.WorkspaceId, book.UserId))).ToList();
    }
}

/// <summary>What was found in the folder of the current person.</summary>
/// <param name="Check">How it ended, when there is nothing to synchronise.</param>
/// <param name="Content">The copy, when it has to be synchronised.</param>
/// <param name="Request">The request it answers, if any.</param>
public sealed record BluecoinsFetch(
    BluecoinsCheck? Check, BluecoinsCopyInfo? Copy, byte[]? Content, DateTimeOffset? Request, BluecoinsMatches Matches, int? ConfirmedRemovals);

/// <summary>Looks at the folder, when it is turned on and its time has come, and downloads its copy only if it changed or the person asked. It writes nothing, so no transaction waits for Google.</summary>
/// <returns>Null when there is nothing to look at: not connected, off or not its time. That is what happens most minutes, so it is not a failure.</returns>
public sealed record FetchBluecoinsCopyQuery : IQuery<BluecoinsFetch?>;

internal sealed class FetchBluecoinsCopyHandler(BluecoinsConnectionReader connections, IBluecoinsDrive drive, IClock clock)
    : IQueryHandler<FetchBluecoinsCopyQuery, BluecoinsFetch?>
{
    public async Task<Result<BluecoinsFetch?>> HandleAsync(FetchBluecoinsCopyQuery query, CancellationToken cancellationToken)
    {
        var connected = await connections.ConnectedAsync(cancellationToken);
        if (connected.IsFailure || !connected.Value.IsDue(clock.UtcNow))
        {
            return Result.Success<BluecoinsFetch?>(null);
        }

        var connection = connected.Value;

        BluecoinsFetch Ended(BluecoinsCheck check, BluecoinsCopyInfo? copy = null) => new(check, copy, null, connection.RequestedAt, connection.RequestedMatches, null);

        var file = await drive.FindCopyAsync(connection.FolderId, cancellationToken);
        if (file.IsFailure)
        {
            return Ended(CheckOf(file.Error));
        }

        if (file.Value is not { } found)
        {
            return Ended(BluecoinsCheck.NoCopy);
        }

        var copy = new BluecoinsCopyInfo(found.Hash, found.ModifiedAt);
        if (connection.RequestedAt is null && connection.CopyHash == found.Hash)
        {
            // What it said of this copy still stands, like that it waits for a confirmation.
            return Ended(connection.LastCheck is BluecoinsCheck.NeedsConfirmation or BluecoinsCheck.InvalidCopy or BluecoinsCheck.OlderCopy
                ? connection.LastCheck.Value : BluecoinsCheck.Unchanged, copy);
        }

        var content = await drive.DownloadAsync(found, cancellationToken);
        return content.IsFailure
            ? Ended(CheckOf(content.Error))
            : new BluecoinsFetch(null, copy, content.Value, connection.RequestedAt, connection.RequestedMatches, connection.RequestedRemovals);
    }

    private static BluecoinsCheck CheckOf(Error error) => error == IBluecoinsDrive.NoAccess ? BluecoinsCheck.NoAccess : BluecoinsCheck.Unavailable;
}

/// <summary>Notes how the look ended and tells the person when something needs them.</summary>
/// <param name="Synced">What was done, when it was synchronised.</param>
/// <param name="Error">Why it was not.</param>
public sealed record RecordBluecoinsCheckCommand(BluecoinsFetch Fetch, BluecoinsSyncResponse? Synced, Error? Error) : ICommand<BluecoinsCheck>;

internal sealed class RecordBluecoinsCheckHandler(
    BluecoinsConnectionReader connections, INotificationPublisher notifications, BluecoinsSchedule schedule, IClock clock)
    : ICommandHandler<RecordBluecoinsCheckCommand, BluecoinsCheck>
{
    private const string Page = "/integrations";

    public async Task<Result<BluecoinsCheck>> HandleAsync(RecordBluecoinsCheckCommand command, CancellationToken cancellationToken)
    {
        if (await connections.FindAsync(cancellationToken) is not { } connection)
        {
            return BluecoinsConnection.NotVerified;
        }

        var check = command.Fetch.Check ?? CheckOf(command.Error);

        // A copy that failed for a reason of the moment is not noted, so that it is taken again.
        connection.Checked(
            check, command.Fetch.Request, check == BluecoinsCheck.Unavailable ? null : command.Fetch.Copy, command.Synced?.WaitingCount,
            clock.UtcNow, schedule.Interval);
        await TellAsync(connection, check, cancellationToken);
        return check;
    }

    private static BluecoinsCheck CheckOf(Error? error) => error?.Code switch
    {
        null => BluecoinsCheck.Synced,
        BluecoinsSyncErrors.TooManyRemovalsCode => BluecoinsCheck.NeedsConfirmation,
        "bluecoins.copy_older" => BluecoinsCheck.OlderCopy,
        "bluecoins.not_a_backup" or "bluecoins.too_large" or "bluecoins.format_unknown" or "bluecoins.copy_date_invalid" => BluecoinsCheck.InvalidCopy,
        _ => BluecoinsCheck.Unavailable
    };

    private async Task TellAsync(BluecoinsConnection connection, BluecoinsCheck check, CancellationToken cancellationToken)
    {
        // Each is said once per copy: the key of the notice carries it.
        var copy = connection.CopyAt?.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) ?? connection.FolderId;
        (string Title, string Body, string Key)? notice = check switch
        {
            BluecoinsCheck.NeedsConfirmation => (
                "Bluecoins necesita que confirmes",
                "La última copia quitaría más movimientos de lo normal. No se cambió nada: revísalos y confirma.", $"confirm:{connection.CopyHash}"),
            BluecoinsCheck.NoAccess => (
                "No se puede leer tu carpeta de Bluecoins", "Dejó de estar compartida o ya no existe. Vuelve a compartirla o elige otra.", $"access:{copy}"),
            BluecoinsCheck.InvalidCopy => (
                "No se pudo leer la copia de Bluecoins", "Puede ser de una versión nueva de la app. Tus movimientos no cambiaron.", $"invalid:{connection.CopyHash}"),
            _ when connection.CopyAt is { } copiedAt && clock.UtcNow - copiedAt > schedule.StaleAfter => (
                "Bluecoins no envía copias", $"La última es de hace más de {schedule.StaleAfter.TotalHours:0} horas. Revisa la sincronización en tu celular.", $"stale:{copy}"),
            _ => null
        };
        if (notice is not var (title, body, key))
        {
            return;
        }

        await notifications.PublishAsync(
            new NotificationRequest(connection.OwnerUserId, connection.WorkspaceId, NotificationCategory.Sync, NotificationSeverity.Warning, title, body, Page, $"bluecoins:{key}"),
            cancellationToken);
    }
}
