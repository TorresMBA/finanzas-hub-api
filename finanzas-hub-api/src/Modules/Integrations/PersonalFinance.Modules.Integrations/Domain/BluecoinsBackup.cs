using System.Globalization;
using PersonalFinance.BuildingBlocks.Domain;

namespace PersonalFinance.Modules.Integrations.Domain;

public static class BluecoinsErrors
{
    public static readonly Error NotABackup = Error.Validation("bluecoins.not_a_backup", "The file is not a readable Bluecoins backup.");

    public static readonly Error TooLarge = Error.Validation("bluecoins.too_large", "The backup is larger than what is accepted.");

    public static readonly Error UnknownFormat = Error.Validation(
        "bluecoins.format_unknown", "The backup comes from a version of Bluecoins whose format has not been checked. Nothing was read from it.");
}

/// <summary>A row of a transaction as it is stored. See docs/adr/ADR-025 for what each column was found to mean.</summary>
public sealed record BluecoinsTransactionRow(
    long Id, long ItemId, long PairId, long AmountMicros, string? Currency, decimal Rate, string? Date, long TypeId, long CategoryId, long AccountId, string? Notes,
    long State, long? Reminder, long? SplitId);

/// <param name="Rate">1 for an account in the base currency.</param>
public sealed record BluecoinsAccountRow(long Id, string? Name, long TypeId, string? TypeName, string? Currency, decimal Rate, bool IsHidden);

/// <summary>The tables of a backup, before giving them a meaning.</summary>
public sealed record BluecoinsTables(
    IReadOnlyList<BluecoinsAccountRow> Accounts, IReadOnlyList<BluecoinsCategory> Categories, IReadOnlyList<BluecoinsTransactionRow> Transactions,
    IReadOnlyDictionary<long, string> Items, ILookup<long, string> Labels)
{
    /// <summary>When something was last changed in the phone, in milliseconds.</summary>
    public long? LastChange { get; init; }
}

/// <param name="IsCreditCard">The ledger asks for its terms, so it is never opened by itself.</param>
public sealed record BluecoinsAccount(long Id, string Name, string TypeName, string Currency, bool IsCreditCard, bool IsHidden);

public sealed record BluecoinsCategory(long Id, string Name, string Group);

/// <summary>Why a movement cannot be taken as it is and waits for a person. It is never fixed by guessing.</summary>
public enum BluecoinsIssue
{
    UnknownType,
    UnknownState,

    /// <summary>Its currency is neither its account's nor the base one, or it brings no usable rate.</summary>
    UnknownCurrency,
    InvalidDate,

    /// <summary>It names an account or a category the backup does not have.</summary>
    MissingReference,
    ZeroAmount,

    /// <summary>An expense that adds money or an income that takes it.</summary>
    UnexpectedSign,

    /// <summary>A transfer in force whose other half was deleted, is not there or does not agree with it.</summary>
    BrokenTransfer
}

/// <summary>
/// One movement of Bluecoins. The two rows of a transfer are one of these, named after the row the money left from.
/// </summary>
/// <param name="Id">The one Bluecoins gives it, which is how it is recognised in the next backup.</param>
/// <param name="CounterId">The other row of a transfer.</param>
/// <param name="IsDeleted">Deleted in the phone; the row stays in the backup.</param>
/// <param name="Amount">Positive and in the currency of its account. An opening balance carries its sign.</param>
/// <param name="CounterAmount">What arrives in the other account of a transfer, in the currency of that account.</param>
/// <param name="SignedAmount">What it does to its account, also when it waits for a person; the other account of a transfer gets the counter amount.</param>
/// <param name="SplitId">Shared by the parts of a purchase that was split. Each part is a movement of its own.</param>
/// <param name="Issue">Null when it can be used, and when it was deleted, which only takes its id. Otherwise the rest is whatever could be read.</param>
public sealed record BluecoinsMovement(
    long Id, long? CounterId, ImportKind Kind, bool IsDeleted, DateOnly? OccurredOn, long AccountId, decimal Amount, long? CounterAccountId, decimal? CounterAmount,
    decimal SignedAmount, string Description, string? Note, long? CategoryId, long? SplitId, IReadOnlyList<string> Labels, BluecoinsIssue? Issue);

/// <summary>
/// What a backup of Bluecoins says, in the terms of this application. The format is not documented by its authors:
/// these rules come from studying real backups, and what does not fit them is marked instead of guessed.
/// </summary>
/// <param name="Reminders">Rows left out because they are the future dates of a reminder, not something that happened.</param>
public sealed record BluecoinsBackup(
    string BaseCurrency, IReadOnlyList<BluecoinsAccount> Accounts, IReadOnlyList<BluecoinsCategory> Categories, IReadOnlyList<BluecoinsMovement> Movements, int Reminders)
{
    public const int MaxBytes = 50 * 1024 * 1024;

    /// <summary>When something was last changed in the phone, in milliseconds. It tells one copy from another and which is newer.</summary>
    public long? LastChange { get; init; }

    /// <summary>Every id that is taken, also by a reminder.</summary>
    public IReadOnlySet<long> RowIds { get; init; } = new HashSet<long>();

    private const long OpeningBalance = 2;
    private const long Expense = 3;
    private const long Income = 4;
    private const long Transfer = 5;
    private const long Deleted = 5;
    private const long InForce = 6;
    private const long ReminderProjection = 9;
    private const long CreditCardType = 8;
    private const decimal Micros = 1_000_000m;

    public static Result<BluecoinsBackup> From(BluecoinsTables tables)
    {
        // Amounts are in the base currency, which is the one whose accounts have a rate of 1. Without knowing it no amount means anything.
        var bases = tables.Accounts.Where(account => account.Rate is 1).Select(account => CurrencyCode(account.Currency)).Distinct().ToList();
        if (bases is not [{ } baseCurrency]
            || HasRepeated(tables.Accounts.Select(account => account.Id)) || HasRepeated(tables.Categories.Select(category => category.Id))
            || HasRepeated(tables.Transactions.Select(row => row.Id)))
        {
            return BluecoinsErrors.UnknownFormat;
        }

        var reader = new RowReader(baseCurrency, tables);
        return new BluecoinsBackup(
            baseCurrency,
            tables.Accounts.Select(account => new BluecoinsAccount(
                account.Id, Clean(account.Name, 120), Clean(account.TypeName, 120), CurrencyCode(account.Currency) ?? string.Empty, account.TypeId == CreditCardType,
                account.IsHidden)).ToList(),
            tables.Categories.Select(category => new BluecoinsCategory(category.Id, Clean(category.Name, 120), Clean(category.Group, 120))).ToList(),
            reader.Read().ToList(),
            tables.Transactions.Count(row => row.Reminder == ReminderProjection))
        {
            LastChange = tables.LastChange,
            RowIds = tables.Transactions.Select(row => row.Id).ToHashSet()
        };
    }

    private static bool HasRepeated(IEnumerable<long> ids)
    {
        var seen = new HashSet<long>();
        return ids.Any(id => !seen.Add(id));
    }

    private static string Clean(string? text, int length)
    {
        var clean = string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length > length ? clean[..length] : clean;
    }

    private static string? CurrencyCode(string? code) => code?.Trim().ToUpperInvariant() is { Length: 3 } valid && valid.All(char.IsAsciiLetterUpper) ? valid : null;

    private sealed class RowReader(string baseCurrency, BluecoinsTables tables)
    {
        private readonly Dictionary<long, BluecoinsTransactionRow> _rows =
            tables.Transactions.Where(row => row.Reminder != ReminderProjection).ToDictionary(row => row.Id);

        private readonly Dictionary<long, string?> _accountCurrencies = tables.Accounts.ToDictionary(account => account.Id, account => CurrencyCode(account.Currency));

        private readonly HashSet<long> _categories = tables.Categories.Select(category => category.Id).ToHashSet();

        public IEnumerable<BluecoinsMovement> Read()
        {
            foreach (var row in _rows.Values)
            {
                if (row.TypeId != Transfer)
                {
                    // An account opened with nothing is written as a balance of zero: there is nothing to register.
                    if (row.TypeId != OpeningBalance || row.AmountMicros != 0)
                    {
                        yield return Single(row);
                    }
                }
                else if (Other(row) is not { } other || row.State != other.State)
                {
                    // A half deleted while the other is in force says nothing by itself: the one in force is the one to look at.
                    if (row.State != Deleted || Other(row) is null)
                    {
                        yield return Describe(row, BluecoinsIssue.BrokenTransfer);
                    }
                }
                else if (row.AmountMicros < 0)
                {
                    yield return Pair(row, other);
                }
            }
        }

        /// <summary>The other half of a transfer: each names the other, one takes what the other brings, and they are of different accounts.</summary>
        private BluecoinsTransactionRow? Other(BluecoinsTransactionRow row) =>
            _rows.TryGetValue(row.PairId, out var other) && other.PairId == row.Id && other.TypeId == Transfer && row.AmountMicros != 0
            && other.AmountMicros == -row.AmountMicros && other.AccountId != row.AccountId
                ? other
                : null;

        private BluecoinsMovement Pair(BluecoinsTransactionRow leaving, BluecoinsTransactionRow arriving)
        {
            var (amountOut, amountIn) = (Math.Abs(AmountOf(leaving) ?? 0), Math.Abs(AmountOf(arriving) ?? 0));
            return Describe(leaving, IssueOf(leaving) ?? IssueOf(arriving)) with
            {
                CounterId = arriving.Id,
                CounterAccountId = arriving.AccountId,
                CounterAmount = amountIn == amountOut ? null : amountIn
            };
        }

        private BluecoinsMovement Single(BluecoinsTransactionRow row)
        {
            var issue = row.TypeId is OpeningBalance or Expense or Income ? IssueOf(row) : BluecoinsIssue.UnknownType;
            if (issue is null && row.TypeId is Expense or Income)
            {
                if (!_categories.Contains(row.CategoryId))
                {
                    issue = BluecoinsIssue.MissingReference;
                }
                else if (row.AmountMicros > 0 == (row.TypeId == Expense))
                {
                    issue = BluecoinsIssue.UnexpectedSign;
                }
            }

            return Describe(row, issue);
        }

        private BluecoinsIssue? IssueOf(BluecoinsTransactionRow row)
        {
            if (row.State is not (Deleted or InForce) || row.Reminder is not null)
            {
                return BluecoinsIssue.UnknownState;
            }

            if (!_accountCurrencies.ContainsKey(row.AccountId))
            {
                return BluecoinsIssue.MissingReference;
            }

            if (DateOf(row) is null)
            {
                return BluecoinsIssue.InvalidDate;
            }

            return AmountOf(row) switch
            {
                null => BluecoinsIssue.UnknownCurrency,
                0 => BluecoinsIssue.ZeroAmount,
                _ => null
            };
        }

        private BluecoinsMovement Describe(BluecoinsTransactionRow row, BluecoinsIssue? issue)
        {
            var kind = row.TypeId switch
            {
                OpeningBalance => ImportKind.OpeningBalance,
                Income => ImportKind.Income,
                Transfer => ImportKind.Transfer,
                _ => ImportKind.Expense
            };
            var amount = AmountOf(row) ?? 0;
            var name = Clean(tables.Items.GetValueOrDefault(row.ItemId), 120);
            if (name.Length == 0)
            {
                name = kind == ImportKind.Transfer ? "Transferencia" : "Movimiento de Bluecoins";
            }

            var note = Clean(row.Notes, 500);
            return new BluecoinsMovement(
                row.Id, null, kind, row.State == Deleted, DateOf(row), row.AccountId, kind == ImportKind.OpeningBalance ? amount : Math.Abs(amount), null, null, amount,
                name, note.Length > 0 ? note : null,
                kind is ImportKind.Income or ImportKind.Expense ? row.CategoryId : null, row.SplitId, tables.Labels[row.Id].ToList(),
                row.State == Deleted ? null : issue);
        }

        /// <summary>
        /// What the movement did to its account, in the currency of the account. It is stored in the base currency, in
        /// millionths, also when it was paid in another one, together with how many units of that one make one of the base.
        /// </summary>
        private decimal? AmountOf(BluecoinsTransactionRow row)
        {
            if (_accountCurrencies.GetValueOrDefault(row.AccountId) is not { } own || CurrencyCode(row.Currency) is not { } paid)
            {
                return null;
            }

            if (own == baseCurrency)
            {
                return decimal.Round(row.AmountMicros / Micros, 2, MidpointRounding.AwayFromZero);
            }

            // The rounding is the last step: rounding the base amount first would move the result by cents.
            return own == paid && row.Rate is > 0 and < 1_000_000
                ? decimal.Round(row.AmountMicros / Micros * row.Rate, 2, MidpointRounding.AwayFromZero)
                : null;
        }

        /// <summary>The day in the phone, which is the day of the movement: there is no time zone to convert.</summary>
        private static DateOnly? DateOf(BluecoinsTransactionRow row) =>
            DateTime.TryParseExact(row.Date, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var moment) && moment.Year is >= 1990 and <= 2100
                ? DateOnly.FromDateTime(moment)
                : null;
    }
}
