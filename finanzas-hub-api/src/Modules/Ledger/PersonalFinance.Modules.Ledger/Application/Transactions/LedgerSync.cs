using Microsoft.EntityFrameworkCore;
using PersonalFinance.BuildingBlocks.Application.Abstractions;
using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Categories.Contracts;
using PersonalFinance.Modules.Ledger.Application.Abstractions;
using PersonalFinance.Modules.Ledger.Application.Accounts;
using PersonalFinance.Modules.Ledger.Contracts;
using PersonalFinance.Modules.Ledger.Contracts.Events;
using PersonalFinance.Modules.Ledger.Domain;

namespace PersonalFinance.Modules.Ledger.Application.Transactions;

/// <summary>
/// Keeps the movements of another application as that application says they are. Everything is about the books of
/// the current person: the owner filter leaves out anything of someone else.
/// </summary>
internal sealed class LedgerSync(
    ILedgerDb db, LedgerScope scope, MovementBuilder builder, IEnumerable<IOperationUsage> usages, ITagLookup tags, IAuditLog audit, IClock clock) : ILedgerSync
{
    private const string Module = "integrations";
    private const string SourceType = "bluecoins";

    /// <summary>Whether the movement belongs to the other application, where it is corrected.</summary>
    public static bool Owns(Operation operation) => operation is { SourceModule: Module, SourceType: SourceType };

    public async Task<IReadOnlyList<LedgerUnsyncedMovement>> GetUnsyncedAsync(CancellationToken cancellationToken)
    {
        var operations = await db.Operations.AsNoTracking().Include(operation => operation.Entries)
            .Where(operation => operation.Status != OperationStatus.Voided && (operation.SourceModule == null || operation.SourceModule != Module)
                && (operation.Kind == OperationKind.Income || operation.Kind == OperationKind.Expense || operation.Kind == OperationKind.Transfer
                    || operation.Kind == OperationKind.OpeningBalance))
            .OrderBy(operation => operation.OccurredOn).ThenBy(operation => operation.Id)
            .ToListAsync(cancellationToken);

        // The fee of a transfer, and the transfer it was charged for, are changed and voided together by the ledger.
        var inUse = await usages.InUseAsync(cancellationToken);
        inUse.UnionWith(operations.Where(operation => operation.SourceId is not null).Select(operation => operation.SourceId!.Value));
        return operations.Select(operation => Describe(operation, CanBeAdopted(operation) && !inUse.Contains(operation.Id))).ToList();
    }

    public async Task<IReadOnlyList<LedgerOutgoingMovement>> GetOutgoingAsync(DateTimeOffset since, IReadOnlyCollection<Guid> synced, CancellationToken cancellationToken)
    {
        var operations = await db.Operations.AsNoTracking().Include(operation => operation.Entries).Include(operation => operation.Tags)
            .Where(operation => operation.Status != OperationStatus.Voided
                && (operation.Kind == OperationKind.Income || operation.Kind == OperationKind.Expense || operation.Kind == OperationKind.Transfer)
                && ((operation.SourceModule == null && operation.CreatedAt >= since) || synced.Contains(operation.Id)))
            .OrderBy(operation => operation.CreatedAt).ThenBy(operation => operation.Id)
            .ToListAsync(cancellationToken);
        if (operations.Count == 0)
        {
            return [];
        }

        var ids = operations.ConvertAll(operation => (Guid?)operation.Id);
        var inUse = await usages.InUseAsync(cancellationToken);
        inUse.UnionWith(await db.Operations.Where(fee => ids.Contains(fee.SourceId) && fee.Status != OperationStatus.Voided)
            .Select(fee => fee.SourceId!.Value).ToListAsync(cancellationToken));
        var names = await tags.GetNamesAsync(operations.SelectMany(operation => operation.Tags).Select(tag => tag.TagId).Distinct().ToList(), cancellationToken);
        return operations.ConvertAll(operation => new LedgerOutgoingMovement(
            operation.Id, operation.CreatedAt, ItemOf(operation, names), CanBeAdopted(operation) && !inUse.Contains(operation.Id)));
    }

    private static LedgerImportItem ItemOf(Operation operation, IReadOnlyDictionary<Guid, string> tagNames)
    {
        // The money of a transfer leaves the first and arrives in the second; the leg between two books has only one.
        var entries = operation.Entries.OrderBy(entry => entry.SignedAmount).ToList();
        var counter = entries.Count > 1 ? entries[^1] : null;
        return new LedgerImportItem(
            Enum.Parse<LedgerImportKind>(operation.Kind.ToString()), entries[0].AccountId, Math.Abs(entries[0].SignedAmount), operation.OccurredOn, operation.Description,
            operation.Note, operation.CategoryId, counter?.AccountId, counter?.SignedAmount,
            operation.Tags.Select(tag => tagNames.GetValueOrDefault(tag.TagId)).OfType<string>().ToList());
    }

    /// <summary>Whether only the person decides about it: no module, goal nor other book has a say.</summary>
    public static bool CanBeAdopted(Operation operation) => operation.SourceModule is null && operation.FundedByGoalId is null && !operation.IsBookTransferLeg;

    private static LedgerUnsyncedMovement Describe(Operation operation, bool canBeAdopted)
    {
        var first = operation.Entries.OrderBy(entry => entry.SignedAmount).First();
        var second = operation.Entries.FirstOrDefault(entry => entry.Id != first.Id);
        return new LedgerUnsyncedMovement(
            operation.Id, Enum.Parse<LedgerImportKind>(operation.Kind.ToString()), first.AccountId, second?.AccountId, operation.OccurredOn, first.SignedAmount,
            second?.SignedAmount, operation.Description, canBeAdopted);
    }

    public async Task<IReadOnlyList<LedgerSyncedEntry>> GetSyncedAsync(CancellationToken cancellationToken) =>
        await db.Operations.AsNoTracking()
            .Where(operation => operation.SourceModule == Module && operation.SourceType == SourceType && operation.Status != OperationStatus.Voided)
            .SelectMany(operation => operation.Entries, (operation, entry) => new LedgerSyncedEntry(operation.Id, entry.AccountId, entry.SignedAmount))
            .ToListAsync(cancellationToken);

    public async Task<LedgerSyncOutcome> ApplyAsync(LedgerSyncBatch batch, CancellationToken cancellationToken)
    {
        var loaded = await builder.LoadAsync(batch.Posts.Select(post => post.Item).Concat(batch.Writes.Select(write => write.Item)).ToList(), cancellationToken);
        if (scope.Owner is not (_, var userId) || loaded.IsFailure)
        {
            var error = loaded.IsFailure ? loaded.Error : LedgerErrors.Unauthenticated;
            return new LedgerSyncOutcome(
                batch.Posts.Select(_ => (Guid?)null).ToList(), batch.Posts.Index().ToDictionary(post => post.Index, _ => error),
                batch.Writes.Index().ToDictionary(write => write.Index, _ => error), batch.Adoptions.Select(adoption => adoption.OperationId).ToHashSet());
        }

        var ids = batch.Writes.Select(write => write.OperationId).Concat(batch.Voids).Concat(batch.Adoptions.Select(adoption => adoption.OperationId)).Concat(batch.Releases ?? []).ToList();
        var operations = await db.Operations.Include(operation => operation.Entries).Include(operation => operation.Tags)
            .Where(operation => ids.Contains(operation.Id)).ToDictionaryAsync(operation => operation.Id, cancellationToken);

        var refusedAdoptions = Adopt(batch.Adoptions, operations, await ChangedAsync(batch.Adoptions, cancellationToken), userId);
        Void(batch, operations, userId);
        Release(batch.Releases ?? [], operations, userId);
        var refusedWrites = Write(batch.Writes, operations, loaded.Value, userId);
        var (posted, refusedPosts) = Post(batch, loaded.Value, userId);
        return new LedgerSyncOutcome(posted, refusedPosts, refusedWrites, refusedAdoptions);
    }

    private (IReadOnlyList<Guid?> Posted, IReadOnlyDictionary<int, Error> Refused) Post(LedgerSyncBatch batch, MovementContext context, Guid userId)
    {
        var (posted, refused, registered) = (new List<Guid?>(batch.Posts.Count), new Dictionary<int, Error>(), new List<Operation>(batch.Posts.Count));
        foreach (var (index, post) in batch.Posts.Index())
        {
            var built = context.Build(post.Item, clock.UtcNow);
            if (built.IsFailure)
            {
                refused[index] = built.Error;
                posted.Add(null);
                continue;
            }

            built.Value.AttributeTo(Module, SourceType, post.SourceId);
            registered.Add(built.Value);
            if (built.Value.OccurredOn >= batch.NewsFrom)
            {
                built.Value.Announce(LedgerOperationChange.Posted);
            }

            posted.Add(built.Value.Id);
        }

        if (registered.Count > 0)
        {
            db.Operations.AddRange(registered);
            LedgerMetrics.OperationsPosted.Add(registered.Count, new KeyValuePair<string, object?>("kind", "Sync"));

            // One line for all of them, as in an import. What changes later leaves its own.
            Record("ledger.sync.posted", registered[0].Id, userId, null, new
            {
                registered.Count, From = registered.Min(operation => operation.OccurredOn), To = registered.Max(operation => operation.OccurredOn)
            });
        }

        return (posted, refused);
    }

    private Dictionary<int, Error> Write(IReadOnlyList<LedgerSyncWrite> writes, Dictionary<Guid, Operation> operations, MovementContext context, Guid userId)
    {
        var refused = new Dictionary<int, Error>();
        foreach (var (index, write) in writes.Index())
        {
            if (!operations.TryGetValue(write.OperationId, out var operation))
            {
                refused[index] = LedgerErrors.TransactionNotFound;
                continue;
            }

            var (before, wasEffective, reason) = (Snapshot.Of(operation), operation.IsEffective, operation.VoidReason);
            operation.RestoreFor(Module);
            var written = context.Rewrite(operation, Module, write.Item);
            if (written.IsFailure)
            {
                // Nothing of it was written: it stays as it was.
                refused[index] = written.Error;
                if (!wasEffective)
                {
                    operation.VoidFor(Module, reason, clock.UtcNow);
                }

                continue;
            }

            Record(wasEffective ? "ledger.transaction.edited" : "ledger.transaction.restored", operation.Id, userId, before, Snapshot.Of(operation));
        }

        return refused;
    }

    private void Void(LedgerSyncBatch batch, Dictionary<Guid, Operation> operations, Guid userId)
    {
        foreach (var operation in batch.Voids.Where(operations.ContainsKey).Select(id => operations[id]).Where(operation => operation.IsEffective))
        {
            if (operation.VoidFor(Module, batch.VoidReason, clock.UtcNow).IsSuccess)
            {
                Record("ledger.transaction.voided", operation.Id, userId, null, new { Status = operation.Status.ToString(), operation.VoidReason, SourceModule = Module });
            }
        }
    }

    /// <summary>The movements that no longer are what the other application was told. Read after loading them, so a change saved later conflicts.</summary>
    private async Task<HashSet<Guid>> ChangedAsync(IReadOnlyList<LedgerSyncAdoption> adoptions, CancellationToken cancellationToken)
    {
        var sent = adoptions.Where(adoption => adoption.AsSent is not null).ToDictionary(adoption => adoption.OperationId, adoption => adoption.AsSent!);
        if (sent.Count == 0)
        {
            return [];
        }

        var unchanged = (await GetOutgoingAsync(clock.UtcNow, sent.Keys, cancellationToken))
            .Where(now => now.CanBeAdopted && sent.TryGetValue(now.OperationId, out var item) && AreSame(now.Item, item)).Select(now => now.OperationId);
        return sent.Keys.Except(unchanged).ToHashSet();
    }

    private static bool AreSame(LedgerImportItem one, LedgerImportItem other) =>
        one with { Tags = other.Tags } == other && one.Tags.Order(StringComparer.Ordinal).SequenceEqual(other.Tags.Order(StringComparer.Ordinal));

    /// <returns>Those that are not adopted.</returns>
    private HashSet<Guid> Adopt(IReadOnlyList<LedgerSyncAdoption> adoptions, Dictionary<Guid, Operation> operations, HashSet<Guid> changed, Guid userId)
    {
        var (adopted, refused) = (new List<Guid>(), changed);
        foreach (var adoption in adoptions.Where(adoption => !changed.Contains(adoption.OperationId)).ToList())
        {
            if (operations.TryGetValue(adoption.OperationId, out var operation) && operation.IsEffective && CanBeAdopted(operation))
            {
                operation.AttributeTo(Module, SourceType, adoption.SourceId);
                adopted.Add(operation.Id);
            }
            else
            {
                refused.Add(adoption.OperationId);
            }
        }

        if (adopted.Count > 0)
        {
            Record("ledger.sync.adopted", adopted[0], userId, null, new { adopted.Count, Operations = adopted });
        }

        return refused;
    }

    private void Release(IReadOnlyList<Guid> releases, Dictionary<Guid, Operation> operations, Guid userId)
    {
        var released = releases.Where(operations.ContainsKey).Select(id => operations[id]).Where(Owns).ToList();
        released.ForEach(operation => operation.Release());
        if (released.Count > 0)
        {
            Record("ledger.sync.released", released[0].Id, userId, null, new { released.Count, Operations = released.ConvertAll(operation => operation.Id) });
        }
    }

    private void Record(string action, Guid operationId, Guid userId, object? before, object after) =>
        audit.Record(new AuditEntry("ledger", action, "operation", operationId) { OwnerUserId = userId, Before = before, After = after });
}

internal static class OperationUsages
{
    /// <summary>The movements of the person that another module points at.</summary>
    public static async Task<HashSet<Guid>> InUseAsync(this IEnumerable<IOperationUsage> usages, CancellationToken cancellationToken)
    {
        var inUse = new HashSet<Guid>();
        foreach (var usage in usages)
        {
            inUse.UnionWith(await usage.OperationsInUseAsync(cancellationToken));
        }

        return inUse;
    }
}
