using Microsoft.EntityFrameworkCore;
using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Categories.Contracts;
using PersonalFinance.Modules.Ledger.Application.Abstractions;
using PersonalFinance.Modules.Ledger.Application.ExchangeRates;
using PersonalFinance.Modules.Ledger.Contracts;
using PersonalFinance.Modules.Ledger.Domain;

namespace PersonalFinance.Modules.Ledger.Application.Transactions;

/// <summary>Reads the accounts, categories, tags and rates many movements need, once for all of them.</summary>
internal sealed class MovementBuilder(ILedgerDb db, ExchangeRateBook rates, ICategoryLookup categories, ITagLookup tags)
{
    /// <summary>Fails only when a name cannot be a tag.</summary>
    public async Task<Result<MovementContext>> LoadAsync(IReadOnlyList<LedgerImportItem> items, CancellationToken cancellationToken)
    {
        // The owner filter leaves out the accounts of anyone else. The ones opened by this same command are not in the database yet.
        var accountIds = items.SelectMany(item => new[] { item.AccountId, item.CounterAccountId ?? item.AccountId }).Distinct().ToList();
        var accounts = (await db.Accounts.Where(account => accountIds.Contains(account.Id)).ToListAsync(cancellationToken))
            .Concat(db.Accounts.Local.Where(account => accountIds.Contains(account.Id)))
            .DistinctBy(account => account.Id).ToDictionary(account => account.Id);
        var known = await categories.GetAsync(items.Select(item => item.CategoryId).OfType<Guid>().Distinct().ToList(), cancellationToken);
        var resolved = await tags.ResolveAsync(items.SelectMany(item => item.Tags).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), cancellationToken);
        return resolved.IsFailure
            ? resolved.Error
            : new MovementContext(
                accounts, known, resolved.Value.ToDictionary(tag => tag.Name, tag => tag.Id, StringComparer.OrdinalIgnoreCase), await rates.LoadAsync(cancellationToken));
    }
}

/// <summary>Turns what another module decided about a movement into an operation, with the rules of the domain.</summary>
public sealed class MovementContext(
    IReadOnlyDictionary<Guid, Account> accounts, IReadOnlyDictionary<Guid, CategoryInfo> categories, IReadOnlyDictionary<string, Guid> tags, RateTable rates)
{
    public Result<Operation> Build(LedgerImportItem item, DateTimeOffset now)
    {
        var sides = SidesOf(item);
        if (sides.IsFailure)
        {
            return sides.Error;
        }

        var (account, counter, counterAmount) = sides.Value;
        var posted = item.Kind switch
        {
            LedgerImportKind.OpeningBalance => Operation.OpenBalance(account, item.Amount, item.OccurredOn, now),
            LedgerImportKind.Transfer => Operation.PostTransfer(account, counter!, item.Amount, counterAmount, item.OccurredOn, item.Description, item.Note, now),
            _ => Operation.PostTransaction(
                KindOf(item.Kind), account, item.Amount, item.CategoryId!.Value, item.OccurredOn, item.Description, null, item.Note, false, now)
        };
        // Only an income or an expense has tags: those of a transfer are left out instead of stopping it.
        if (posted.IsSuccess && posted.Value.IsTransaction && item.Tags.Count > 0)
        {
            var tagged = posted.Value.SetTags(TagsOf(item));
            posted = tagged.IsFailure ? tagged.Error : posted;
        }

        if (posted.IsSuccess)
        {
            ExchangeRateBook.Value(posted.Value, rates);
        }

        return posted;
    }

    /// <summary>Writes over a movement the module registered before.</summary>
    public Result Rewrite(Operation operation, string module, LedgerImportItem item)
    {
        var sides = SidesOf(item);
        if (sides.IsFailure)
        {
            return sides.Error;
        }

        var (account, counter, counterAmount) = sides.Value;
        var before = operation.Entries.Select(entry => (entry.AccountId, entry.Amount)).ToHashSet();
        var written = operation.RewriteAs(
            module, KindOf(item.Kind), account, counter, item.Amount, counterAmount, item.CategoryId, item.OccurredOn, item.Description, item.Note);
        if (written.IsFailure)
        {
            return written;
        }

        if (operation.Entries.Any(entry => !before.Contains((entry.AccountId, entry.Amount))))
        {
            // The price in another currency and the rate stated for it were those of the amount before.
            operation.PriceIn(null, null);
            operation.UseRate(null, null);
        }

        ExchangeRateBook.Value(operation, rates);
        return operation.IsTransaction ? operation.SetTagsFor(module, TagsOf(item)) : Result.Success();
    }

    private static OperationKind KindOf(LedgerImportKind kind) => Enum.Parse<OperationKind>(kind.ToString());

    private List<Guid> TagsOf(LedgerImportItem item) => item.Tags.Where(tags.ContainsKey).Select(name => tags[name]).Distinct().ToList();

    private Result<(Account Account, Account? Counter, decimal? CounterAmount)> SidesOf(LedgerImportItem item)
    {
        if (!accounts.TryGetValue(item.AccountId, out var account))
        {
            return LedgerErrors.AccountNotFound;
        }

        if (item.Kind == LedgerImportKind.Transfer)
        {
            if (item.CounterAccountId is not { } counterId || !accounts.TryGetValue(counterId, out var counter))
            {
                return LedgerErrors.AccountNotFound;
            }

            return (account, counter, account.Currency == counter.Currency ? null : item.CounterAmount);
        }

        if (item.Kind != LedgerImportKind.OpeningBalance)
        {
            if (item.CategoryId is not { } categoryId || !categories.TryGetValue(categoryId, out var category))
            {
                return LedgerErrors.CategoryNotFound;
            }

            if ((category.Use == CategoryUse.Income) != (item.Kind == LedgerImportKind.Income))
            {
                return Error.BusinessRule("ledger.category_kind_mismatch", "An income needs an income category and an expense an expense category.");
            }
        }

        return (account, null, null);
    }
}
