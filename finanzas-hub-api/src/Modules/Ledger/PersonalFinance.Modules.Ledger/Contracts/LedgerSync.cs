using PersonalFinance.BuildingBlocks.Domain;

namespace PersonalFinance.Modules.Ledger.Contracts;

/// <summary>A movement that is new in the application the person registers in.</summary>
/// <param name="SourceId">What it is in the other module: there is one movement per id.</param>
public sealed record LedgerSyncPost(Guid SourceId, LedgerImportItem Item);

/// <summary>What a movement already here says now. One that was voided comes back into force.</summary>
public sealed record LedgerSyncWrite(Guid OperationId, LedgerImportItem Item);

/// <summary>A movement registered by hand or imported from a file that turns out to be one of the other application.</summary>
/// <param name="AsSent">What the other application was told it is: one that says something else by now is refused. Null takes it as it is.</param>
public sealed record LedgerSyncAdoption(Guid OperationId, Guid SourceId, LedgerImportItem? AsSent = null);

/// <param name="Releases">Movements that stop being of the other application, because they never got there: the person can change them again.</param>
/// <param name="NewsFrom">New movements from this day on are told like any other: a large one, a budget that runs out. Null tells nothing.</param>
public sealed record LedgerSyncBatch(
    IReadOnlyList<LedgerSyncPost> Posts, IReadOnlyList<LedgerSyncWrite> Writes, IReadOnlyList<Guid> Voids, IReadOnlyList<LedgerSyncAdoption> Adoptions, string VoidReason,
    DateOnly? NewsFrom = null, IReadOnlyList<Guid>? Releases = null);

/// <summary>What could not be done does not stop the rest: it says why, by the position it had in its list.</summary>
/// <param name="Posted">The id of the operation of each post; null for one that was refused.</param>
/// <param name="RefusedAdoptions">The operations that are not adopted: voided, changed or in use since they were read.</param>
public sealed record LedgerSyncOutcome(
    IReadOnlyList<Guid?> Posted, IReadOnlyDictionary<int, Error> RefusedPosts, IReadOnlyDictionary<int, Error> RefusedWrites, IReadOnlySet<Guid> RefusedAdoptions);

/// <summary>A movement in force that the synchronisation did not register, to recognise it in the other application.</summary>
/// <param name="Amount">What it did to the account: negative when money left it.</param>
/// <param name="CounterAmount">What arrived in the other account of a transfer.</param>
/// <param name="CanBeAdopted">False when something else depends on it: a goal, an investment, a shared expense or the fee of a transfer.</param>
public sealed record LedgerUnsyncedMovement(
    Guid OperationId, LedgerImportKind Kind, Guid AccountId, Guid? CounterAccountId, DateOnly OccurredOn, decimal Amount, decimal? CounterAmount, string Description,
    bool CanBeAdopted);

/// <summary>A movement in force as the person registered it here, to tell the other application about it.</summary>
/// <param name="RegisteredAt">When it was registered, which is not the day it happened.</param>
/// <param name="CanBeAdopted">False when something else depends on it: see <see cref="LedgerUnsyncedMovement"/>.</param>
public sealed record LedgerOutgoingMovement(Guid OperationId, DateTimeOffset RegisteredAt, LedgerImportItem Item, bool CanBeAdopted);

/// <summary>What a movement of the synchronisation does to an account.</summary>
public sealed record LedgerSyncedEntry(Guid OperationId, Guid AccountId, decimal SignedAmount);

/// <summary>
/// How the movements the current person keeps in another application stay the same here. They belong to that
/// application: nobody edits or voids them by hand. Only new and recent ones are announced: what is brought of the
/// past, edited or voided gives no notice of a large movement nor budget alert.
/// </summary>
public interface ILedgerSync
{
    /// <summary>Income, expenses, transfers and opening balances in force that are not of the synchronisation.</summary>
    Task<IReadOnlyList<LedgerUnsyncedMovement>> GetUnsyncedAsync(CancellationToken cancellationToken);

    /// <summary>What the movements of the synchronisation in force do to each account.</summary>
    Task<IReadOnlyList<LedgerSyncedEntry>> GetSyncedAsync(CancellationToken cancellationToken);

    /// <summary>The income, expenses and transfers registered by hand from a moment on, and those of the synchronisation named.</summary>
    Task<IReadOnlyList<LedgerOutgoingMovement>> GetOutgoingAsync(DateTimeOffset since, IReadOnlyCollection<Guid> synced, CancellationToken cancellationToken);

    /// <summary>Registers, writes again, voids, adopts and releases movements in the transaction of the caller.</summary>
    Task<LedgerSyncOutcome> ApplyAsync(LedgerSyncBatch batch, CancellationToken cancellationToken);
}

/// <summary>
/// Implemented by a module that keeps the id of a movement the person registered as theirs, and later voids or edits
/// it. Such a movement cannot become one of another application.
/// </summary>
public interface IOperationUsage
{
    /// <returns>The operations of the current person the module depends on.</returns>
    Task<IReadOnlySet<Guid>> OperationsInUseAsync(CancellationToken cancellationToken);
}
