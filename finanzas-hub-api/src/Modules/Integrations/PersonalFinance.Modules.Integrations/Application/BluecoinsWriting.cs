using Microsoft.EntityFrameworkCore;
using PersonalFinance.BuildingBlocks.Application.Abstractions;
using PersonalFinance.BuildingBlocks.Application.Messaging;
using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Integrations.Application.Abstractions;
using PersonalFinance.Modules.Integrations.Domain;
using PersonalFinance.Modules.Ledger.Contracts;
using PersonalFinance.Modules.Notifications.Contracts;

namespace PersonalFinance.Modules.Integrations.Application;

/// <summary>How many movements go in one copy, and how long the phone has to have left its files alone. From the configuration.</summary>
public sealed record BluecoinsWritingLimits(int MaxMovements, TimeSpan Quiet);

/// <summary>Starts or stops writing in Bluecoins what is registered here. What was registered before turning it on never goes.</summary>
public sealed record TurnBluecoinsWritingCommand(bool On) : ICommand<BluecoinsConnectionResponse>;

internal sealed class TurnBluecoinsWritingHandler(BluecoinsConnectionReader reader, BluecoinsOutgoing outgoing, IBluecoinsDrive drive, IAuditLog audit, IClock clock)
    : ICommandHandler<TurnBluecoinsWritingCommand, BluecoinsConnectionResponse>
{
    public async Task<Result<BluecoinsConnectionResponse>> HandleAsync(TurnBluecoinsWritingCommand command, CancellationToken cancellationToken)
    {
        var connected = await reader.ConnectedAsync(cancellationToken);
        if (connected.IsFailure)
        {
            return connected.Error;
        }

        var connection = connected.Value;
        if (command.On == connection.WritesSince is not null)
        {
            return await reader.DescribeAsync(connection, cancellationToken);
        }

        var turned = connection.TurnWriting(command.On, clock.UtcNow);
        if (turned.IsFailure)
        {
            return turned.Error;
        }

        if (command.On)
        {
            // Said now, while the person is looking, and not with the first expense that does not arrive.
            var target = await WritableAsync(drive, connection.FolderId, cancellationToken);
            if (target.IsFailure)
            {
                return target.Error;
            }
        }
        else
        {
            await outgoing.ReleaseUnsentAsync(cancellationToken);
        }

        audit.Record(new AuditEntry("integrations", command.On ? "bluecoins.writing_on" : "bluecoins.writing_off", "bluecoins_connection", connection.Id)
        {
            OwnerUserId = connection.OwnerUserId
        });
        return await reader.DescribeAsync(connection, cancellationToken);
    }

    /// <summary>The files of a folder, when they are there and it is shared to edit.</summary>
    public static async Task<Result<BluecoinsDriveTarget>> WritableAsync(IBluecoinsDrive drive, string folderId, CancellationToken cancellationToken)
    {
        var found = await drive.FindTargetAsync(folderId, cancellationToken);
        if (found.IsFailure)
        {
            return found.Error;
        }

        if (found.Value is not { } target)
        {
            return BluecoinsConnectionReader.NoCopy;
        }

        return target.CanWrite ? target : IBluecoinsDrive.ReadOnly;
    }
}

/// <param name="Currency">That of the account the money left from, or arrived in for an income.</param>
public sealed record BluecoinsOutgoingResponse(
    Guid OperationId, ImportKind Kind, DateOnly OccurredOn, string Description, decimal Amount, string Currency, BluecoinsOutgoingState State);

/// <summary>What was registered here and is not in the phone yet, newest first.</summary>
public sealed record ListBluecoinsOutgoingQuery : IQuery<IReadOnlyList<BluecoinsOutgoingResponse>>;

internal sealed class ListBluecoinsOutgoingHandler(IIntegrationsDb db, BluecoinsConnectionReader connections, BluecoinsReader reader, BluecoinsOutgoing outgoing)
    : IQueryHandler<ListBluecoinsOutgoingQuery, IReadOnlyList<BluecoinsOutgoingResponse>>
{
    public async Task<Result<IReadOnlyList<BluecoinsOutgoingResponse>>> HandleAsync(ListBluecoinsOutgoingQuery query, CancellationToken cancellationToken)
    {
        if (await connections.FindAsync(cancellationToken) is not { WritesSince: { } since } || await reader.FindAsync(cancellationToken) is not { } sync)
        {
            return Result.Success<IReadOnlyList<BluecoinsOutgoingResponse>>([]);
        }

        var awaiting = await db.BluecoinsLinks.AsNoTracking().Where(link => link.IsAwaiting).ToDictionaryAsync(link => link.OperationId, cancellationToken);
        var currencies = (await reader.AccountsAsync(cancellationToken)).ToDictionary(account => account.Id, account => account.Currency);
        var movements = await outgoing.RegisteredAsync(since, awaiting.Values, cancellationToken);
        return movements.Reverse().Take(BluecoinsReader.MaxListed).Select(movement =>
        {
            var currency = currencies.GetValueOrDefault(movement.Item.AccountId);
            return new BluecoinsOutgoingResponse(
                movement.OperationId, Enum.Parse<ImportKind>(movement.Item.Kind.ToString()), movement.Item.OccurredOn, movement.Item.Description, movement.Item.Amount,
                currency ?? string.Empty,
                awaiting.TryGetValue(movement.OperationId, out var link) ? StateOf(link) : BluecoinsOutgoing.StateOf(movement, sync, currency));
        }).ToList();
    }

    private static BluecoinsOutgoingState StateOf(BluecoinsLink link) => link.SentAt is null ? BluecoinsOutgoingState.Waiting : BluecoinsOutgoingState.Sent;
}

/// <summary>A copy of the phone kept from before writing in it.</summary>
public sealed record BluecoinsOriginalResponse(Guid Id, DateTimeOffset CopiedAt, DateTimeOffset SavedAt);

public sealed record ListBluecoinsOriginalsQuery : IQuery<IReadOnlyList<BluecoinsOriginalResponse>>;

internal sealed class ListBluecoinsOriginalsHandler(IIntegrationsDb db) : IQueryHandler<ListBluecoinsOriginalsQuery, IReadOnlyList<BluecoinsOriginalResponse>>
{
    public async Task<Result<IReadOnlyList<BluecoinsOriginalResponse>>> HandleAsync(ListBluecoinsOriginalsQuery query, CancellationToken cancellationToken) =>
        await db.BluecoinsOriginals.AsNoTracking().OrderByDescending(original => original.SavedAt)
            .Select(original => new BluecoinsOriginalResponse(original.Id, original.CopiedAt, original.SavedAt)).ToListAsync(cancellationToken);
}

public sealed record GetBluecoinsOriginalQuery(Guid Id) : IQuery<BluecoinsOriginal>;

internal sealed class GetBluecoinsOriginalHandler(IIntegrationsDb db) : IQueryHandler<GetBluecoinsOriginalQuery, BluecoinsOriginal>
{
    private static readonly Error NotFound = Error.NotFound("bluecoins.original_not_found", "That copy is not kept any more.");

    public async Task<Result<BluecoinsOriginal>> HandleAsync(GetBluecoinsOriginalQuery query, CancellationToken cancellationToken) =>
        await db.BluecoinsOriginals.AsNoTracking().SingleOrDefaultAsync(original => original.Id == query.Id, cancellationToken) is { } original ? original : NotFound;
}

/// <summary>The files of the cloud, downloaded to write in them.</summary>
public sealed record BluecoinsDraft(BluecoinsDriveTarget Target, string FolderId, byte[] Content, byte[] Tracker);

/// <summary>
/// After a look at the folder that ended well, downloads what has to be written over if there is something to send.
/// It writes nothing here, so no transaction waits for Google.
/// </summary>
/// <returns>Null when it is off or there is nothing to send, which is what happens most times.</returns>
public sealed record DraftBluecoinsCopyQuery : IQuery<BluecoinsDraft?>;

internal sealed class DraftBluecoinsCopyHandler(
    IIntegrationsDb db, BluecoinsConnectionReader connections, BluecoinsReader reader, BluecoinsOutgoing outgoing, IBluecoinsDrive drive, BluecoinsWritingLimits limits, IClock clock)
    : IQueryHandler<DraftBluecoinsCopyQuery, BluecoinsDraft?>
{
    public async Task<Result<BluecoinsDraft?>> HandleAsync(DraftBluecoinsCopyQuery query, CancellationToken cancellationToken)
    {
        var connected = await connections.ConnectedAsync(cancellationToken);
        if (connected.IsFailure || connected.Value is not { IsEnabled: true, WritesSince: { } since, LastCheck: BluecoinsCheck.Synced or BluecoinsCheck.Unchanged } connection
            || !await HasSomethingAsync(since, cancellationToken))
        {
            return Result.Success<BluecoinsDraft?>(null);
        }

        var found = await TurnBluecoinsWritingHandler.WritableAsync(drive, connection.FolderId, cancellationToken);
        if (found.IsFailure)
        {
            return found.Error;
        }

        // The phone writes the copy and, seconds later, the tracker: in between they do not go together.
        var target = found.Value;
        var untouchedSince = clock.UtcNow - limits.Quiet;
        if (target.Copy.Hash != connection.CopyHash || target.Copy.ModifiedAt > untouchedSince || target.Tracker.ModifiedAt > untouchedSince)
        {
            return IBluecoinsDrive.Changed;
        }

        var content = await drive.DownloadAsync(target.Copy, cancellationToken);
        var tracker = content.IsFailure ? content : await drive.DownloadAsync(target.Tracker, cancellationToken);
        return tracker.IsFailure ? tracker.Error : new BluecoinsDraft(target, connection.FolderId, content.Value, tracker.Value);
    }

    private async Task<bool> HasSomethingAsync(DateTimeOffset since, CancellationToken cancellationToken)
    {
        if (await db.BluecoinsLinks.AnyAsync(link => link.IsAwaiting && link.SentAt == null, cancellationToken))
        {
            return true;
        }

        if (await reader.FindAsync(cancellationToken) is not { } sync)
        {
            return false;
        }

        var currencies = (await reader.AccountsAsync(cancellationToken)).ToDictionary(account => account.Id, account => account.Currency);
        return (await outgoing.RegisteredAsync(since, [], cancellationToken)).Any(movement =>
            outgoing.HasHappened(movement)
            && BluecoinsOutgoing.StateOf(movement, sync, currencies.GetValueOrDefault(movement.Item.AccountId)) == BluecoinsOutgoingState.Waiting);
    }
}

/// <summary>A new copy ready to be left in the cloud, and the links of what it carries.</summary>
/// <param name="IsFull">It carries as many as one copy takes: there may be more.</param>
public sealed record BluecoinsParcel(BluecoinsDriveTarget Target, string FolderId, BluecoinsNewCopy Copy, IReadOnlyList<Guid> LinkIds, bool IsFull);

/// <summary>
/// Gives each movement the id it will have in Bluecoins and makes the copy that carries them. The ids are kept before
/// anything leaves: if what follows fails halfway, the movements are still recognised when they come back.
/// </summary>
/// <returns>Null when there was nothing to send after all.</returns>
public sealed record PackBluecoinsCopyCommand(BluecoinsDraft Draft) : ICommand<BluecoinsParcel?>;

internal sealed class PackBluecoinsCopyHandler(
    IIntegrationsDb db, BluecoinsReader reader, BluecoinsConnectionReader connections, BluecoinsOutgoing outgoing, IBluecoinsBackups backups, IBluecoinsWriter writer, ILedgerSync ledger,
    IRowLock rows, IAuditLog audit, BluecoinsWritingLimits limits, IClock clock) : ICommandHandler<PackBluecoinsCopyCommand, BluecoinsParcel?>
{
    public async Task<Result<BluecoinsParcel?>> HandleAsync(PackBluecoinsCopyCommand command, CancellationToken cancellationToken)
    {
        var draft = command.Draft;
        var read = backups.Read(draft.Content);
        if (read.IsFailure)
        {
            return read.Error;
        }

        if (await db.BluecoinsSyncs.AsNoTracking().Select(row => (Guid?)row.Id).SingleOrDefaultAsync(cancellationToken) is not { } syncId)
        {
            return BluecoinsSyncErrors.NotConfigured;
        }

        await rows.LockAsync<BluecoinsSync>(syncId, cancellationToken);
        var sync = (await reader.FindAsync(cancellationToken))!;
        if (await connections.FindAsync(cancellationToken) is not { WritesSince: { } since } connection || connection.CopyHash != draft.Target.Copy.Hash)
        {
            // Turned off, or a newer copy was brought meanwhile.
            return IBluecoinsDrive.Changed;
        }

        var (backup, links) = (read.Value, await db.BluecoinsLinks.ToListAsync(cancellationToken));
        var planner = await reader.PlannerAsync(backup, sync, links, cancellationToken);
        var packing = new Packing(backup, sync, links, outgoing);
        var unsent = links.Where(link => link is { IsAwaiting: true, SentAt: null }).ToList();

        // One that looks like another of the phone waits for the person to say whether they are the same.
        var alike = planner.Plan(backup).Select(change => change.MatchId).OfType<Guid>().ToHashSet();
        var movements = await outgoing.RegisteredAsync(since, unsent, cancellationToken);
        var again = movements.Where(movement => unsent.Exists(link => link.OperationId == movement.OperationId))
            .Select(movement => packing.Repeat(movement, unsent.Find(link => link.OperationId == movement.OperationId)!)).OfType<Packed>().Take(limits.MaxMovements).ToList();
        var taken = movements
            .Where(movement => movement.CanBeAdopted && outgoing.HasHappened(movement) && !alike.Contains(movement.OperationId) && !unsent.Exists(link => link.OperationId == movement.OperationId))
            .Select(packing.Take).OfType<Packed>().Take(limits.MaxMovements - again.Count).ToList();
        if (again.Count + taken.Count == 0)
        {
            return Result.Success<BluecoinsParcel?>(null);
        }

        var additions = again.Concat(taken).Select(packed => packed.Addition).OfType<BluecoinsAddition>().ToList();
        var written = writer.Add(draft.Content, draft.Tracker, additions);
        if (written.IsFailure)
        {
            return written.Error;
        }

        // Read again with the same rules as any other copy: it has to say exactly what was meant, and nothing less than before.
        var check = backups.Read(written.Value.Content);
        if (check.IsFailure || check.Value.Movements.Count != backup.Movements.Count + additions.Count || check.Value.LastChange != written.Value.LastChange)
        {
            return BluecoinsErrors.UnknownFormat;
        }

        var made = LinksOf(taken, check.Value, planner, sync);
        if (made.Count != taken.Count)
        {
            return BluecoinsErrors.UnknownFormat;
        }

        // From here on they are of Bluecoins, where they are corrected: changing them here would leave the two places apart.
        db.BluecoinsLinks.AddRange(made);
        var sent = movements.ToDictionary(movement => movement.OperationId, movement => movement.Item);
        var adopted = await ledger.ApplyAsync(
            new LedgerSyncBatch([], [], [], made.ConvertAll(link => new LedgerSyncAdoption(link.OperationId, link.Id, sent[link.OperationId])), string.Empty), cancellationToken);
        if (adopted.RefusedAdoptions.Count > 0)
        {
            // One was edited or voided while the copy was being made: this copy says what it was. The next try says what it is.
            return IBluecoinsDrive.Changed;
        }

        if (!connection.Wrote(backup.LastChange) && !links.Exists(link => link.IsAwaiting && backup.RowIds.Contains(link.ExternalId)))
        {
            await KeepAsync(sync, draft, cancellationToken);
        }

        connection.Writing(written.Value.LastChange);
        audit.Record(new AuditEntry("integrations", "bluecoins.written", "bluecoins_connection", connection.Id)
        {
            OwnerUserId = connection.OwnerUserId, After = new { New = taken.Count, Again = again.Count }
        });
        return new BluecoinsParcel(draft.Target, draft.FolderId, written.Value, [.. again.Select(packed => packed.LinkId!.Value), .. made.Select(link => link.Id)], again.Count + taken.Count == limits.MaxMovements);
    }

    /// <summary>What each new movement is in the copy just made, as it will be found when it comes back. Fewer than asked if one does not say what was meant.</summary>
    private static List<BluecoinsLink> LinksOf(IReadOnlyList<Packed> taken, BluecoinsBackup copy, BluecoinsPlanner planner, BluecoinsSync sync)
    {
        var found = copy.Movements.ToDictionary(movement => movement.Id);
        return taken.Select(packed => (packed.OperationId, Addition: packed.Addition!))
            .Select(packed => found.TryGetValue(packed.Addition.Id, out var there) && planner.FingerprintOf(there) is { } fingerprint
                ? BluecoinsLink.Outgoing(
                    sync.WorkspaceId, sync.OwnerUserId, packed.Addition.Id, packed.Addition.CounterId, packed.Addition.Kind, fingerprint, packed.OperationId)
                : null)
            .OfType<BluecoinsLink>().ToList();
    }

    /// <summary>Keeps a copy the phone made, once however many times writing on it is tried.</summary>
    private async Task KeepAsync(BluecoinsSync sync, BluecoinsDraft draft, CancellationToken cancellationToken)
    {
        if (await db.BluecoinsOriginals.AnyAsync(original => original.CopiedAt == draft.Target.Copy.ModifiedAt, cancellationToken))
        {
            return;
        }

        var old = await db.BluecoinsOriginals.OrderByDescending(original => original.SavedAt).Skip(BluecoinsOriginal.Kept - 1).Select(original => original.Id).ToListAsync(cancellationToken);
        await db.BluecoinsOriginals.Where(original => old.Contains(original.Id)).ExecuteDeleteAsync(cancellationToken);
        db.BluecoinsOriginals.Add(BluecoinsOriginal.Keep(sync.WorkspaceId, sync.OwnerUserId, draft.Target.Copy.ModifiedAt, draft.Content, clock.UtcNow));
    }

    /// <param name="Addition">Null when the copy already has it, from an attempt that stopped halfway.</param>
    /// <param name="LinkId">That of one taken before.</param>
    private sealed record Packed(Guid OperationId, BluecoinsAddition? Addition, Guid? LinkId);

    /// <summary>Says a movement in the terms of a copy.</summary>
    private sealed class Packing(BluecoinsBackup backup, BluecoinsSync sync, IReadOnlyList<BluecoinsLink> links, BluecoinsOutgoing outgoing)
    {
        private readonly HashSet<long> _ids =
            [.. backup.RowIds, .. links.Select(link => link.ExternalId), .. links.Select(link => link.CounterExternalId).OfType<long>()];

        private readonly Dictionary<long, string> _accounts = backup.Accounts.ToDictionary(account => account.Id, account => account.Currency);

        /// <summary>When several categories of Bluecoins are the same one here, it goes to the one used the most.</summary>
        private readonly Dictionary<(long Id, bool IsIncome), int> _uses = backup.Movements
            .Where(movement => movement is { IsDeleted: false, CategoryId: not null }).GroupBy(movement => (movement.CategoryId!.Value, movement.Kind == ImportKind.Income))
            .ToDictionary(group => group.Key, group => group.Count());

        public Packed? Take(LedgerOutgoingMovement movement) => Describe(movement, null) is { } addition ? new Packed(movement.OperationId, addition, null) : null;

        /// <summary>One taken before, with the ids it was given then.</summary>
        public Packed? Repeat(LedgerOutgoingMovement movement, BluecoinsLink link)
        {
            if (backup.RowIds.Contains(link.ExternalId))
            {
                return new Packed(movement.OperationId, null, link.Id);
            }

            return Describe(movement, (link.ExternalId, link.CounterExternalId)) is { } addition ? new Packed(movement.OperationId, addition, link.Id) : null;
        }

        /// <param name="ids">Those it already has; null gives it new ones.</param>
        /// <returns>Null when it has no place in this copy.</returns>
        private BluecoinsAddition? Describe(LedgerOutgoingMovement movement, (long Id, long? CounterId)? ids)
        {
            var item = movement.Item;
            var isTransfer = item.Kind == LedgerImportKind.Transfer;
            var isIncome = item.Kind == LedgerImportKind.Income;
            var account = AccountOf(item.AccountId);
            var counter = isTransfer ? AccountOf(item.CounterAccountId) : null;
            long? category = isTransfer ? null : CategoryOf(item.CategoryId, isIncome);
            if (account is null || (isTransfer ? counter is null || (item.CounterAmount ?? item.Amount) != item.Amount : category is null))
            {
                return null;
            }

            var (id, counterId) = ids ?? NewIds(movement.RegisteredAt, isTransfer);
            return new BluecoinsAddition(
                id, counterId, Enum.Parse<ImportKind>(item.Kind.ToString()), outgoing.MomentOf(movement), account.Value, counter, item.Amount, backup.BaseCurrency, category,
                item.Description, item.Note, item.Tags);
        }

        private long? AccountOf(Guid? accountId) =>
            BluecoinsOutgoing.ExternalOf(sync, accountId) is { } id && _accounts.GetValueOrDefault(id) == backup.BaseCurrency ? id : null;

        private long? CategoryOf(Guid? categoryId, bool isIncome) => sync.Categories
            .Where(map => map.CategoryId == categoryId && map.IsIncome == isIncome && backup.Categories.Any(category => category.Id == map.ExternalId))
            .OrderByDescending(map => _uses.GetValueOrDefault((map.ExternalId, isIncome))).ThenBy(map => map.ExternalId)
            .Select(map => (long?)map.ExternalId).FirstOrDefault();

        /// <summary>There, an id is the millisecond it was registered at, and the halves of a transfer go one after the other.</summary>
        private (long Id, long? CounterId) NewIds(DateTimeOffset registeredAt, bool isTransfer)
        {
            var id = registeredAt.ToUnixTimeMilliseconds();
            while (_ids.Contains(id) || (isTransfer && _ids.Contains(id + 1)))
            {
                id++;
            }

            _ids.Add(id);
            if (!isTransfer)
            {
                return (id, null);
            }

            _ids.Add(id + 1);
            return (id, id + 1);
        }
    }
}

/// <summary>Leaves the copy in the cloud. It writes nothing here, so no transaction waits for Google.</summary>
/// <returns>The copy as it was left there.</returns>
public sealed record SendBluecoinsParcelQuery(BluecoinsParcel Parcel) : IQuery<BluecoinsCopyInfo>;

internal sealed class SendBluecoinsParcelHandler(IBluecoinsDrive drive) : IQueryHandler<SendBluecoinsParcelQuery, BluecoinsCopyInfo>
{
    public async Task<Result<BluecoinsCopyInfo>> HandleAsync(SendBluecoinsParcelQuery query, CancellationToken cancellationToken)
    {
        var left = await drive.ReplaceAsync(query.Parcel.Target, query.Parcel.FolderId, query.Parcel.Copy.Content, query.Parcel.Copy.Tracker, cancellationToken);
        return left.IsFailure ? left.Error : new BluecoinsCopyInfo(left.Value.Hash, left.Value.ModifiedAt);
    }
}

/// <summary>Notes how writing ended.</summary>
/// <param name="Parcel">What was sent, when it got to be.</param>
/// <param name="Left">The copy as it was left in the cloud.</param>
/// <param name="Error">Why it was not.</param>
public sealed record RecordBluecoinsWriteCommand(BluecoinsParcel? Parcel, BluecoinsCopyInfo? Left, Error? Error) : ICommand<BluecoinsWrite>;

internal sealed class RecordBluecoinsWriteHandler(IIntegrationsDb db, BluecoinsConnectionReader connections, INotificationPublisher notifications, IClock clock)
    : ICommandHandler<RecordBluecoinsWriteCommand, BluecoinsWrite>
{
    public async Task<Result<BluecoinsWrite>> HandleAsync(RecordBluecoinsWriteCommand command, CancellationToken cancellationToken)
    {
        if (await connections.FindAsync(cancellationToken) is not { } connection)
        {
            return BluecoinsConnection.NotVerified;
        }

        var outcome = command.Left is null ? OutcomeOf(command.Error) : BluecoinsWrite.Written;
        connection.NoteWrite(outcome, command.Left, command.Parcel?.IsFull == true, clock.UtcNow);
        if (command is { Left: not null, Parcel.LinkIds: { } carried })
        {
            var links = await db.BluecoinsLinks.Where(link => carried.Contains(link.Id)).ToListAsync(cancellationToken);
            links.ForEach(link => link.Sent(clock.UtcNow));
        }

        var body = outcome switch
        {
            BluecoinsWrite.ReadOnly => "Tu carpeta está compartida solo como lector. Cámbiala a editor en Google Drive.",
            BluecoinsWrite.Refused => "La copia de tu celular tiene un formato que no conocemos. No la modificamos.",
            _ => null
        };
        if (body is not null)
        {
            await notifications.PublishAsync(
                new NotificationRequest(
                    connection.OwnerUserId, connection.WorkspaceId, NotificationCategory.Sync, NotificationSeverity.Warning, "No pudimos enviar tus movimientos a Bluecoins", body,
                    "/integrations", $"bluecoins:write:{outcome}:{connection.WritesSince?.ToUnixTimeSeconds()}"),
                cancellationToken);
        }

        return outcome;
    }

    private static BluecoinsWrite OutcomeOf(Error? error) => error switch
    {
        _ when error == IBluecoinsDrive.ReadOnly => BluecoinsWrite.ReadOnly,
        _ when error == IBluecoinsDrive.Changed => BluecoinsWrite.Postponed,
        _ when error == BluecoinsErrors.UnknownFormat || error == BluecoinsErrors.NotABackup || error == BluecoinsErrors.TooLarge => BluecoinsWrite.Refused,
        _ => BluecoinsWrite.Unavailable
    };
}
