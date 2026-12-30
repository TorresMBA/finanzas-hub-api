using Microsoft.EntityFrameworkCore;
using PersonalFinance.Modules.Ledger.Application.Abstractions;
using PersonalFinance.Modules.Ledger.Application.ExchangeRates;
using PersonalFinance.Modules.Ledger.Domain;

namespace PersonalFinance.Modules.Ledger.Application.Accounts;

/// <summary>What an account had when the person started to follow it in the application.</summary>
/// <param name="Amount">In the currency of the account; negative for a debt.</param>
/// <param name="ConvertedAmount">In the currency of the balances; null when there is no rate for it.</param>
public sealed record OpenedAccountResponse(Guid AccountId, string Name, string Currency, decimal Amount, decimal? ConvertedAmount);

/// <summary>
/// How the money went from the start of a period to its end: Start + Opened + the net of the period + Other = End.
/// An opening balance is not income, so it is told apart from it. Balances are valued at the latest rate, as net worth is.
/// </summary>
/// <param name="Currency">The one every amount is in: the one the list is filtered by, or the base currency.</param>
/// <param name="Opened">The opening balances of the accounts opened in the period.</param>
/// <param name="Other">
/// What is neither: balance adjustments, transfers with an account left out (a goal, another book), movements of an
/// account outside net worth, and changes in the exchange rates.
/// </param>
/// <param name="MissingRates">Currencies that could not be converted and are left out of the amounts.</param>
public sealed record PeriodBalancesResponse(
    string Currency, decimal Start, decimal Opened, decimal Other, decimal End, IReadOnlyList<OpenedAccountResponse> OpenedAccounts, IReadOnlyList<string> MissingRates);

/// <summary>Balances at both ends of a period, over the accounts that count in net worth or over the one asked for.</summary>
internal sealed class PeriodBalanceReader(ILedgerDb db, AccountBalances balances)
{
    /// <param name="currency">Only the accounts in this currency, with nothing converted. Null brings all of them to the base one.</param>
    /// <param name="net">Income minus expenses of the period, in the currency of the answer.</param>
    /// <returns>Null when there is no currency to give the amounts in.</returns>
    public async Task<PeriodBalancesResponse?> ReadAsync(
        DateOnly from, DateOnly to, Guid? accountId, string? currency, decimal net, RateTable rates, CancellationToken cancellationToken)
    {
        var table = currency is null ? rates : new RateTable(currency, []);
        if (table.BaseCurrency is not { } target)
        {
            return null;
        }

        var accounts = await db.Accounts.AsNoTracking()
            .Where(account => accountId != null ? account.Id == accountId : account.ArchivedAt == null && account.IncludeInNetWorth)
            .Where(account => currency == null || account.Currency == currency)
            .Select(account => new { account.Id, account.Name, account.Currency })
            .ToListAsync(cancellationToken);
        // Nothing can come before the first day of the calendar.
        var before = from == DateOnly.MinValue ? new Dictionary<Guid, decimal>() : await balances.AllAsync(cancellationToken, from.AddDays(-1));
        var after = await balances.AllAsync(cancellationToken, to);
        var openings = await db.Operations.AsNoTracking()
            .Where(operation => operation.Kind == OperationKind.OpeningBalance && operation.Status != OperationStatus.Voided
                && operation.OccurredOn >= from && operation.OccurredOn <= to)
            .SelectMany(operation => operation.Entries)
            .GroupBy(entry => entry.AccountId)
            .Select(group => new { AccountId = group.Key, Amount = group.Sum(entry => entry.SignedAmount) })
            .ToDictionaryAsync(row => row.AccountId, row => row.Amount, cancellationToken);

        var (start, opened, end) = (new BaseSum(table), new BaseSum(table), new BaseSum(table));
        foreach (var account in accounts)
        {
            start.Add(account.Currency, before.GetValueOrDefault(account.Id));
            opened.Add(account.Currency, openings.GetValueOrDefault(account.Id));
            end.Add(account.Currency, after.GetValueOrDefault(account.Id));
        }

        return new PeriodBalancesResponse(
            target, start.Total, opened.Total, end.Total - start.Total - opened.Total - net, end.Total,
            accounts.Where(account => openings.ContainsKey(account.Id))
                .OrderBy(account => account.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(account => new OpenedAccountResponse(
                    account.Id, account.Name, account.Currency, openings[account.Id], table.ToBase(account.Currency, openings[account.Id])))
                .ToList(),
            start.Missing.Union(opened.Missing).Union(end.Missing).Order(StringComparer.Ordinal).ToList());
    }
}
