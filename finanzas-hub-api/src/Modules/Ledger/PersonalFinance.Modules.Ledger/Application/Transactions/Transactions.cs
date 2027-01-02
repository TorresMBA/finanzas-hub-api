using Microsoft.EntityFrameworkCore;
using PersonalFinance.BuildingBlocks.Application.Abstractions;
using PersonalFinance.BuildingBlocks.Application.Messaging;
using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Ledger.Application.Abstractions;
using PersonalFinance.Modules.Ledger.Application.ExchangeRates;
using PersonalFinance.Modules.Ledger.Application.Transfers;
using PersonalFinance.Modules.Ledger.Contracts.Events;
using PersonalFinance.Modules.Ledger.Domain;

namespace PersonalFinance.Modules.Ledger.Application.Transactions;

/// <param name="Amount">Positive, in the currency of the account.</param>
/// <param name="Tags">Names of tags. A name that is not a tag yet becomes one.</param>
/// <param name="Pending">Registered but still to be reviewed. It counts in balances all the same.</param>
/// <param name="Foreign">The price in another currency and the rate the person states, both optional.</param>
public sealed record PostTransactionCommand(
    TransactionType Type, Guid AccountId, decimal Amount, Guid CategoryId, DateOnly OccurredOn, string Description, string? Merchant, string? Note,
    IReadOnlyList<string>? Tags, bool Pending, string IdempotencyKey, ForeignTerms? Foreign = null)
    : ICommand<TransactionResponse>, IIdempotentCommand;

/// <summary>What a transaction says about other currencies. Every field is optional.</summary>
/// <param name="OriginalAmount">The price in the currency something was sold in, with <paramref name="OriginalCurrency"/>.</param>
/// <param name="FxRate">Units of the base currency per unit of the account's, instead of the rate of the person's table.</param>
public sealed record ForeignTerms(decimal? OriginalAmount, string? OriginalCurrency, decimal? FxRate);

internal sealed class PostTransactionHandler(ILedgerDb db, TransactionReader reader, ExchangeRateBook rates, IAuditLog audit, IClock clock)
    : ICommandHandler<PostTransactionCommand, TransactionResponse>
{
    public async Task<Result<TransactionResponse>> HandleAsync(PostTransactionCommand command, CancellationToken cancellationToken)
    {
        // The owner filter makes an account of someone else indistinguishable from one that does not exist.
        if (await db.Accounts.SingleOrDefaultAsync(account => account.Id == command.AccountId, cancellationToken) is not { } account)
        {
            return LedgerErrors.AccountNotFound;
        }

        var category = await reader.ValidateCategoryAsync(command.Type, command.CategoryId, null, cancellationToken);
        if (category.IsFailure)
        {
            return category.Error;
        }

        var posted = Operation.PostTransaction(
            command.Type.ToKind(), account, command.Amount, command.CategoryId, command.OccurredOn, command.Description, command.Merchant, command.Note,
            command.Pending, clock.UtcNow);
        if (posted.IsFailure)
        {
            return posted.Error;
        }

        var operation = posted.Value;
        var tagged = await reader.SetTagsAsync(operation, command.Tags, cancellationToken);
        if (tagged.IsFailure)
        {
            return tagged.Error;
        }

        var foreign = operation.Agree(command.Foreign, rates.BaseCurrency);
        if (foreign.IsFailure)
        {
            return foreign.Error;
        }

        await rates.ValueAsync(operation, cancellationToken);
        operation.Announce(LedgerOperationChange.Posted);
        db.Operations.Add(operation);
        LedgerMetrics.OperationsPosted.Add(1, new KeyValuePair<string, object?>("kind", operation.Kind.ToString()));
        audit.Record(new AuditEntry("ledger", "ledger.transaction.posted", "operation", operation.Id)
        {
            OwnerUserId = operation.OwnerUserId,
            After = Snapshot.Of(operation)
        });
        return await reader.DescribeAsync(operation, cancellationToken);
    }
}

/// <summary>Replaces what a transaction says. Amount, account and date can change too; the audit trail keeps both versions.</summary>
public sealed record EditTransactionCommand(
    Guid TransactionId, TransactionType Type, Guid AccountId, decimal Amount, Guid CategoryId, DateOnly OccurredOn, string Description, string? Merchant,
    string? Note, IReadOnlyList<string>? Tags, ForeignTerms? Foreign = null)
    : ICommand<TransactionResponse>;

internal sealed class EditTransactionHandler(ILedgerDb db, TransactionReader reader, ExchangeRateBook rates, IAuditLog audit)
    : ICommandHandler<EditTransactionCommand, TransactionResponse>
{
    public async Task<Result<TransactionResponse>> HandleAsync(EditTransactionCommand command, CancellationToken cancellationToken)
    {
        if (await db.FindOperationAsync(command.TransactionId, cancellationToken) is not { } operation)
        {
            return LedgerErrors.TransactionNotFound;
        }

        if (await db.Accounts.SingleOrDefaultAsync(account => account.Id == command.AccountId, cancellationToken) is not { } account)
        {
            return LedgerErrors.AccountNotFound;
        }

        var category = await reader.ValidateCategoryAsync(command.Type, command.CategoryId, operation.CategoryId, cancellationToken);
        if (category.IsFailure)
        {
            return category.Error;
        }

        var before = Snapshot.Of(operation);
        var edited = operation.Edit(
            command.Type.ToKind(), account, command.Amount, command.CategoryId, command.OccurredOn, command.Description, command.Merchant, command.Note);
        if (edited.IsFailure)
        {
            return edited.Error;
        }

        var tagged = await reader.SetTagsAsync(operation, command.Tags, cancellationToken);
        if (tagged.IsFailure)
        {
            return tagged.Error;
        }

        var foreign = operation.Agree(command.Foreign, rates.BaseCurrency);
        if (foreign.IsFailure)
        {
            return foreign.Error;
        }

        // The amount is a row of its own. Touching the movement makes whoever took it as it was meanwhile, like the
        // synchronisation with Bluecoins, conflict with this edit instead of leaving the two places apart.
        db.Operations.Entry(operation).Property(saved => saved.Description).IsModified = true;

        // The amount, the account or the date may have changed, and with them what it is worth in the base currency.
        await rates.ValueAsync(operation, cancellationToken);
        operation.Announce(LedgerOperationChange.Edited);
        audit.Record(new AuditEntry("ledger", "ledger.transaction.edited", "operation", operation.Id)
        {
            OwnerUserId = operation.OwnerUserId,
            Before = before,
            After = Snapshot.Of(operation)
        });
        return await reader.DescribeAsync(operation, cancellationToken);
    }
}

public sealed record ConfirmTransactionCommand(Guid TransactionId) : ICommand<TransactionResponse>;

internal sealed class ConfirmTransactionHandler(ILedgerDb db, TransactionReader reader, IAuditLog audit) : ICommandHandler<ConfirmTransactionCommand, TransactionResponse>
{
    public async Task<Result<TransactionResponse>> HandleAsync(ConfirmTransactionCommand command, CancellationToken cancellationToken)
    {
        if (await db.FindOperationAsync(command.TransactionId, cancellationToken) is not { } operation)
        {
            return LedgerErrors.TransactionNotFound;
        }

        var confirmed = operation.Confirm();
        if (confirmed.IsFailure)
        {
            return confirmed.Error;
        }

        audit.Record(new AuditEntry("ledger", "ledger.transaction.confirmed", "operation", operation.Id) { OwnerUserId = operation.OwnerUserId });
        return await reader.DescribeAsync(operation, cancellationToken);
    }
}

/// <summary>Takes the transaction out of every sum. It stays in the list of voided ones, with who and why.</summary>
public sealed record VoidTransactionCommand(Guid TransactionId, string? Reason) : ICommand<TransactionResponse>;

internal sealed class VoidTransactionHandler(ILedgerDb db, TransactionReader reader, OtherBooks books, IAuditLog audit, IClock clock)
    : ICommandHandler<VoidTransactionCommand, TransactionResponse>
{
    public async Task<Result<TransactionResponse>> HandleAsync(VoidTransactionCommand command, CancellationToken cancellationToken)
    {
        if (await db.FindOperationAsync(command.TransactionId, cancellationToken) is not { } operation)
        {
            return LedgerErrors.TransactionNotFound;
        }

        var wasEffective = operation.IsEffective;
        var before = Snapshot.Of(operation);
        var voided = operation.Void(command.Reason, clock.UtcNow);
        if (voided.IsFailure)
        {
            return voided.Error;
        }

        if (wasEffective)
        {
            operation.Announce(LedgerOperationChange.Voided);
            await VoidFeeAsync(operation, command.Reason, cancellationToken);
            await VoidCounterpartAsync(operation, command.Reason, cancellationToken);
        }

        if (wasEffective)
        {
            audit.Record(new AuditEntry("ledger", "ledger.transaction.voided", "operation", operation.Id)
            {
                OwnerUserId = operation.OwnerUserId,
                Before = before,
                After = new { Status = operation.Status.ToString(), operation.VoidReason }
            });
        }

        return await reader.DescribeAsync(operation, cancellationToken);
    }

    /// <summary>A transfer between books is one in both: voiding the leg of one book voids the leg of the other (ADR-023).</summary>
    private async Task VoidCounterpartAsync(Operation leg, string? reason, CancellationToken cancellationToken)
    {
        if (await books.FindCounterpartAsync(leg, cancellationToken) is not { IsEffective: true } counterpart)
        {
            return;
        }

        var before = Snapshot.Of(counterpart);
        if (counterpart.VoidAsCounterpartOf(leg, reason, clock.UtcNow).IsSuccess)
        {
            audit.Record(new AuditEntry("ledger", "ledger.transaction.voided", "operation", counterpart.Id)
            {
                OwnerUserId = counterpart.OwnerUserId,
                Before = before,
                After = new { Status = counterpart.Status.ToString(), counterpart.VoidReason, VoidedWith = leg.Id }
            });
        }
    }

    /// <summary>The fee the bank charged for a transfer goes with it: voiding the transfer voids the fee.</summary>
    private async Task VoidFeeAsync(Operation transfer, string? reason, CancellationToken cancellationToken)
    {
        if (transfer.Kind != OperationKind.Transfer)
        {
            return;
        }

        if (await db.FindFeeAsync(transfer.Id, cancellationToken) is { } fee)
        {
            fee.VoidFee(reason, audit, clock);
        }
    }
}

public sealed record GetTransactionQuery(Guid TransactionId) : IQuery<TransactionResponse>;

internal sealed class GetTransactionHandler(ILedgerDb db, TransactionReader reader) : IQueryHandler<GetTransactionQuery, TransactionResponse>
{
    public async Task<Result<TransactionResponse>> HandleAsync(GetTransactionQuery query, CancellationToken cancellationToken) =>
        await db.Operations.AsNoTracking().Include(operation => operation.Entries).SingleOrDefaultAsync(operation => operation.Id == query.TransactionId, cancellationToken)
            is { } operation
            ? await reader.DescribeAsync(operation, cancellationToken)
            : LedgerErrors.TransactionNotFound;
}

internal static class Snapshot
{
    /// <summary>What the audit trail keeps of an operation: every field a person can change.</summary>
    public static object Of(Operation operation)
    {
        if (operation.IsBookTransferLeg)
        {
            var leg = operation.Entries.First();
            return new
            {
                Kind = operation.Kind.ToString(),
                Status = operation.Status.ToString(),
                leg.AccountId,
                Direction = leg.Direction.ToString(),
                leg.Amount,
                leg.Currency,
                operation.CounterpartOperationId,
                operation.OccurredOn,
                operation.Description,
                operation.Note
            };
        }

        if (operation.Kind == OperationKind.Transfer)
        {
            var leaving = operation.Entries.First(candidate => candidate.Direction == EntryDirection.Out);
            var arriving = operation.Entries.First(candidate => candidate.Direction == EntryDirection.In);
            return new
            {
                Kind = operation.Kind.ToString(),
                Status = operation.Status.ToString(),
                FromAccountId = leaving.AccountId,
                AmountOut = leaving.Amount,
                CurrencyOut = leaving.Currency,
                ToAccountId = arriving.AccountId,
                AmountIn = arriving.Amount,
                CurrencyIn = arriving.Currency,
                operation.OccurredOn,
                operation.Description,
                operation.Note
            };
        }

        var entry = operation.Entries.First();
        return new
        {
            Kind = operation.Kind.ToString(),
            Status = operation.Status.ToString(),
            entry.Amount,
            entry.Currency,
            entry.AccountId,
            operation.OccurredOn,
            operation.CategoryId,
            operation.Description,
            operation.Merchant,
            operation.Note,
            operation.OriginalAmount,
            operation.OriginalCurrency,
            operation.ManualFxRate,
            Tags = operation.Tags.Select(tag => tag.TagId).ToList()
        };
    }
}

/// <summary>A fee the bank charged apart for a transfer: an expense of the origin account that the ledger itself attributes to the transfer.</summary>
internal static class TransferFees
{
    public const string Module = "ledger";
    public const string Type = "transfer_fee";

    /// <summary>The expense category a fee goes to. It is created for whoever does not have it yet.</summary>
    public const string Category = "Comisiones";

    public const string Description = "Comisión de transferencia";

    /// <summary>The fee of a transfer still in force. The database keeps it to one.</summary>
    public static Task<Operation?> FindFeeAsync(this ILedgerDb db, Guid transferId, CancellationToken cancellationToken) =>
        db.Operations.Include(operation => operation.Entries).SingleOrDefaultAsync(
            operation => operation.SourceModule == Module && operation.SourceType == Type && operation.SourceId == transferId && operation.Status != OperationStatus.Voided,
            cancellationToken);

    public static void VoidFee(this Operation fee, string? reason, IAuditLog audit, IClock clock)
    {
        var before = Snapshot.Of(fee);
        fee.VoidFor(Module, reason, clock.UtcNow);
        fee.Announce(LedgerOperationChange.Voided);
        audit.Record(new AuditEntry("ledger", "ledger.transaction.voided", "operation", fee.Id)
        {
            OwnerUserId = fee.OwnerUserId,
            Before = before,
            After = new { Status = fee.Status.ToString(), fee.VoidReason }
        });
    }
}

internal static class TransactionMapping
{
    /// <summary>The price in another currency and the stated rate; null terms clear both.</summary>
    public static Result Agree(this Operation operation, ForeignTerms? terms, string? baseCurrency)
    {
        var priced = operation.PriceIn(terms?.OriginalAmount, terms?.OriginalCurrency);
        return priced.IsFailure ? priced : operation.UseRate(terms?.FxRate, baseCurrency);
    }

    public static OperationKind ToKind(this TransactionType type) => type == TransactionType.Income ? OperationKind.Income : OperationKind.Expense;

    public static Task<Operation?> FindOperationAsync(this ILedgerDb db, Guid operationId, CancellationToken cancellationToken) =>
        db.Operations.Include(operation => operation.Entries).SingleOrDefaultAsync(operation => operation.Id == operationId, cancellationToken);
}
