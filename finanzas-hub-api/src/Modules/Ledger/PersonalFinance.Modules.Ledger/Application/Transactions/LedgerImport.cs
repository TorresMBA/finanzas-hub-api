using Microsoft.EntityFrameworkCore;
using PersonalFinance.BuildingBlocks.Application.Abstractions;
using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Ledger.Application.Abstractions;
using PersonalFinance.Modules.Ledger.Application.Accounts;
using PersonalFinance.Modules.Ledger.Contracts;
using PersonalFinance.Modules.Ledger.Domain;

namespace PersonalFinance.Modules.Ledger.Application.Transactions;

/// <summary>
/// Registers the movements of a file with the rules of the domain, reading accounts, categories, tags and rates
/// once for all of them instead of once per movement. Everything is about the accounts of the current person.
/// </summary>
internal sealed class LedgerImport(
    ILedgerDb db, LedgerScope scope, MovementBuilder builder, IEnumerable<IOperationUsage> usages, IAuditLog audit, IClock clock) : ILedgerImport
{
    private static readonly Error InUse = Error.BusinessRule(
        "ledger.import.in_use", "Another application, a goal or a shared expense depends on some of these movements.");

    public async Task<Result<Guid>> OpenAccountAsync(string name, LedgerAccountType type, string currency, CancellationToken cancellationToken)
    {
        if (scope.Owner is not (var workspaceId, var userId))
        {
            return LedgerErrors.Unauthenticated;
        }

        if (type is LedgerAccountType.CreditCard or LedgerAccountType.GoalFund or LedgerAccountType.Investment)
        {
            return Error.Validation("ledger.import.account_type_invalid", "An import opens bank accounts, cash and wallets. Open a credit card from the accounts.");
        }

        var opened = Account.Open(workspaceId, userId, name, Enum.Parse<AccountType>(type.ToString()), currency, null, clock.UtcNow);
        if (opened.IsFailure)
        {
            return opened.Error;
        }

        var account = opened.Value;
        if (await db.NameIsTakenAsync(account, cancellationToken) || db.Accounts.Local.Any(other => other.NameKey == account.NameKey))
        {
            return LedgerErrors.AccountNameTaken;
        }

        db.Accounts.Add(account);
        audit.Record(new AuditEntry("ledger", "ledger.account.opened", "account", account.Id)
        {
            OwnerUserId = userId,
            After = new { account.Name, Type = account.Type.ToString(), account.Currency, Origin = "import" }
        });
        return account.Id;
    }

    public async Task<IReadOnlyList<LedgerEntryKey>> GetEntryKeysAsync(DateOnly from, DateOnly to, CancellationToken cancellationToken) =>
        await db.Entries.AsNoTracking()
            .Where(entry => entry.IsEffective && entry.OccurredOn >= from && entry.OccurredOn <= to)
            .Select(entry => new LedgerEntryKey(entry.AccountId, entry.OccurredOn, entry.SignedAmount))
            .ToListAsync(cancellationToken);

    public async Task<LedgerImportOutcome> PostAsync(IReadOnlyList<LedgerImportItem> items, CancellationToken cancellationToken)
    {
        if (scope.Owner is not (_, var userId))
        {
            return new LedgerImportOutcome([], null, LedgerErrors.Unauthenticated);
        }

        var loaded = await builder.LoadAsync(items, cancellationToken);
        if (loaded.IsFailure)
        {
            return new LedgerImportOutcome([], items.Index().First(item => item.Item.Tags.Count > 0).Index, loaded.Error);
        }

        var now = clock.UtcNow;
        var operations = new List<Operation>(items.Count);
        foreach (var (index, item) in items.Index())
        {
            var posted = loaded.Value.Build(item, now);
            if (posted.IsFailure)
            {
                return new LedgerImportOutcome([], index, posted.Error);
            }

            operations.Add(posted.Value);
        }

        db.Operations.AddRange(operations);
        LedgerMetrics.OperationsPosted.Add(operations.Count, new KeyValuePair<string, object?>("kind", "Import"));
        if (operations.Count > 0)
        {
            // One line for the whole file: the movements are history, and each can still be edited or voided with its own trail.
            audit.Record(new AuditEntry("ledger", "ledger.import.posted", "operation", operations[0].Id)
            {
                OwnerUserId = userId,
                After = new { operations.Count, From = operations.Min(operation => operation.OccurredOn), To = operations.Max(operation => operation.OccurredOn) }
            });
        }

        return new LedgerImportOutcome(operations.Select(operation => operation.Id).ToList(), null, null);
    }

    public async Task<LedgerImportStanding> GetStandingAsync(IReadOnlyCollection<Guid> operationIds, CancellationToken cancellationToken)
    {
        // The ones registered by this same command are not in the database yet.
        var ids = operationIds.ToHashSet();
        var operations = (await InForce(ids).AsNoTracking().ToListAsync(cancellationToken))
            .Concat(db.Operations.Local.Where(operation => ids.Contains(operation.Id) && operation.Status != OperationStatus.Voided))
            .DistinctBy(operation => operation.Id).ToList();
        return new LedgerImportStanding(operations.Count, await CountInUseAsync(operations, cancellationToken));
    }

    public async Task<Result<int>> VoidAsync(IReadOnlyCollection<Guid> operationIds, string reason, CancellationToken cancellationToken)
    {
        if (scope.Owner is not (_, var userId))
        {
            return LedgerErrors.Unauthenticated;
        }

        var operations = await InForce(operationIds).ToListAsync(cancellationToken);
        if (await CountInUseAsync(operations, cancellationToken) > 0)
        {
            return InUse;
        }

        foreach (var operation in operations)
        {
            var voided = operation.Void(reason, clock.UtcNow);
            if (voided.IsFailure)
            {
                return voided.Error;
            }
        }

        // A fee added later to one of its transfers goes with it, as when voiding it by hand.
        var ids = operations.ConvertAll(operation => (Guid?)operation.Id);
        foreach (var fee in await db.Operations.Include(operation => operation.Entries)
                     .Where(fee => fee.SourceModule == TransferFees.Module && fee.SourceType == TransferFees.Type && ids.Contains(fee.SourceId) && fee.Status != OperationStatus.Voided)
                     .ToListAsync(cancellationToken))
        {
            fee.VoidFee(reason, audit, clock);
        }

        if (operations.Count > 0)
        {
            audit.Record(new AuditEntry("ledger", "ledger.import.voided", "operation", operations[0].Id)
            {
                OwnerUserId = userId,
                After = new { operations.Count, VoidReason = reason, Operations = operations.ConvertAll(operation => operation.Id) }
            });
        }

        return operations.Count;
    }

    /// <summary>The owner filter leaves out the ones of anyone else.</summary>
    private IQueryable<Operation> InForce(IReadOnlyCollection<Guid> operationIds) =>
        db.Operations.Include(operation => operation.Entries).Where(operation => operationIds.Contains(operation.Id) && operation.Status != OperationStatus.Voided);

    private async Task<int> CountInUseAsync(List<Operation> operations, CancellationToken cancellationToken)
    {
        var inUse = await usages.InUseAsync(cancellationToken);
        return operations.Count(operation => !LedgerSync.CanBeAdopted(operation) || inUse.Contains(operation.Id));
    }
}
