using PersonalFinance.BuildingBlocks.Domain;

namespace PersonalFinance.Modules.Ledger.Contracts;

/// <summary>Mirrors the type of an account for modules that must not see the Ledger domain.</summary>
public enum LedgerAccountType
{
    Bank,
    Cash,
    Wallet,
    CreditCard,
    GoalFund,
    Investment
}

public enum LedgerMovementKind
{
    Income,
    Expense,
    Transfer
}

/// <summary>What a person has and owes, in the base currency of the workspace.</summary>
/// <param name="BaseCurrency">Null while the workspace has no base currency; every amount is then zero.</param>
/// <param name="Debts">Positive: what is owed.</param>
/// <param name="MissingRates">Currencies with money in them and no exchange rate. They are left out of the amounts.</param>
public sealed record LedgerNetWorth(string? BaseCurrency, decimal NetWorth, decimal Assets, decimal Debts, IReadOnlyList<string> MissingRates);

/// <summary>Income and expenses of one calendar month, in the base currency.</summary>
/// <param name="GoalFundedExpense">The part of <paramref name="Expense"/> paid with the savings of a goal.</param>
public sealed record LedgerMonthFlow(int Year, int Month, decimal Income, decimal Expense, decimal GoalFundedExpense = 0);

public sealed record LedgerFlow(IReadOnlyList<LedgerMonthFlow> Months, IReadOnlyList<string> MissingRates);

/// <summary>What one category moved in a period, in the base currency. A subcategory is reported apart from its parent.</summary>
public sealed record LedgerCategoryTotal(Guid CategoryId, bool IsIncome, decimal Amount, int Count);

public sealed record LedgerCategoryTotals(IReadOnlyList<LedgerCategoryTotal> Categories, IReadOnlyList<string> MissingRates);

/// <param name="Balance">In the currency of the account; negative when it is owed.</param>
/// <param name="BaseBalance">The balance in the base currency; null when there is no rate for its currency.</param>
/// <param name="CreditLimit">Set for a credit card.</param>
public sealed record LedgerAccountBalance(
    Guid Id, string Name, LedgerAccountType Type, string Currency, decimal Balance, decimal? BaseBalance, decimal? CreditLimit, bool IncludeInNetWorth,
    bool IsFavorite = false);

/// <param name="SignedAmount">Negative when the money left the account. For a transfer, what left the origin account.</param>
/// <param name="CounterAccountName">The destination account of a transfer.</param>
public sealed record LedgerMovement(
    Guid Id, LedgerMovementKind Kind, DateOnly OccurredOn, string Description, decimal SignedAmount, string Currency, string AccountName,
    string? CounterAccountName, Guid? CategoryId, string? Merchant = null, string? Note = null);

/// <summary>Where the expenses of a period went, shop by shop.</summary>
/// <param name="Name">The way of writing it used most often.</param>
/// <param name="Amount">In the base currency.</param>
public sealed record LedgerMerchantTotal(string Name, int Count, decimal Amount);

public sealed record LedgerMerchantTotals(IReadOnlyList<LedgerMerchantTotal> Merchants, IReadOnlyList<string> MissingRates);

/// <summary>One expense, or what was given back of one, as a budget lists it.</summary>
/// <param name="Amount">In the currency of the account; negative for a refund, which takes from what was spent.</param>
/// <param name="CategoryId">The category it went on, which may be a subcategory of the one asked for.</param>
/// <param name="BaseAmount">In the base currency; null when there is no rate for its currency.</param>
public sealed record LedgerExpense(
    Guid Id, DateOnly OccurredOn, string Description, Guid CategoryId, string AccountName, decimal Amount, string Currency, decimal? BaseAmount);

/// <param name="Debt">Positive, in the currency of the card.</param>
public sealed record LedgerCardDue(Guid AccountId, string Name, string Currency, decimal Debt, DateOnly DueOn);

/// <summary>A day of the cycle of a credit card: the statement closes, or the payment is due.</summary>
/// <param name="Debt">Positive, in the currency of the card; only on the next payment and while the card owes something.</param>
public sealed record LedgerCardDate(Guid AccountId, string Name, string Currency, DateOnly Date, bool IsClosing, decimal? Debt);

/// <summary>An income or an expense another module asks the ledger to register for the current person.</summary>
/// <param name="IdempotencyKey">The same key registers once, however many times it is sent.</param>
/// <param name="FundedByGoalId">The goal whose savings paid the expense, so the reports can tell.</param>
/// <param name="Currency">The one the amount is in: an account in another is refused. Left out when the caller already checked it.</param>
public sealed record LedgerTransactionRequest(
    bool IsExpense, Guid AccountId, decimal Amount, Guid CategoryId, DateOnly OccurredOn, string Description, string IdempotencyKey,
    Guid? FundedByGoalId = null, string? Currency = null);

/// <summary>What a movement says of something people share: the part of it that follows when that something changes.</summary>
public sealed record LinkedMovement(decimal Amount, DateOnly OccurredOn, string Description);

/// <summary>
/// How other modules register money in the ledger. It runs the same use case as a person registering it by
/// hand, in the transaction of the caller and for the current person: nobody writes in the books of someone else.
/// </summary>
public interface ILedgerPosting
{
    /// <summary>
    /// Voids a movement of the current person, as they would by hand. A movement of someone else is not found:
    /// nobody undoes what is in the ledger of another person.
    /// </summary>
    Task<Result> VoidAsync(Guid operationId, string reason, CancellationToken cancellationToken);

    /// <summary>
    /// Voids the movement another person registered for something both of them share, when the current person
    /// undoes that shared thing: a payment between them, an expense of a group. The movement stops existing in
    /// the real world, so leaving it would leave money that is not there. Only the movement with that id and that
    /// owner is found, and nothing about it is returned. Voiding one already voided succeeds.
    /// </summary>
    Task<Result> VoidLinkedAsync(Guid operationId, Guid ownerUserId, string reason, CancellationToken cancellationToken);

    /// <summary>
    /// Changes the expense a person registered for something shared, when that something changes, whoever of them
    /// changes it. Only what changed follows, and not a description its owner had rewritten. Only the movement with
    /// that id and that owner is found, and nothing about it is returned to someone else.
    /// </summary>
    /// <param name="currency">The one the amounts are in: a movement its owner took to an account in another is refused.</param>
    /// <returns>Whether the movement changed; false when there was nothing to change or its owner had voided it.</returns>
    Task<Result<bool>> EditLinkedAsync(
        Guid operationId, Guid ownerUserId, LinkedMovement before, LinkedMovement after, string currency, CancellationToken cancellationToken);

    /// <summary>Voids a movement registered with <see cref="MoveGoalMoneyAsync"/>. Only a movement of the current person is found.</summary>
    Task<Result> VoidGoalMoveAsync(Guid operationId, string reason, CancellationToken cancellationToken);

    /// <summary>
    /// Gives back part of a contribution to a goal that was cancelled: a transfer from the fund it went into to the
    /// account it came from, in the ledger of its owner, who may not be the current person. Only a contribution of
    /// that owner registered by the goals is found.
    /// </summary>
    /// <param name="contributionOperationId">The transfer of the contribution, as <see cref="MoveGoalMoneyAsync"/> returned it.</param>
    /// <param name="sourceId">What in the goals this movement is: there is one movement per id.</param>
    /// <returns>The id of the operation; null when the account the money came from is archived and nothing moved.</returns>
    Task<Result<Guid?>> ReturnGoalMoneyAsync(
        Guid contributionOperationId, Guid ownerUserId, decimal amount, DateOnly occurredOn, string description, Guid sourceId, CancellationToken cancellationToken);

    /// <summary>
    /// Registers money that comes back to the current person for an expense of a category. It enters the account
    /// and takes away from what the category spent, so being repaid is never counted as an income.
    /// </summary>
    /// <param name="currency">The one the amount is in: an account in another is refused.</param>
    /// <returns>The id of the operation.</returns>
    Task<Result<Guid>> PostRefundAsync(Guid accountId, decimal amount, string currency, Guid categoryId, DateOnly occurredOn, string description, CancellationToken cancellationToken);

    /// <summary>
    /// Opens the account where the current person keeps what they put aside for a goal. It starts empty and
    /// outside their net worth; the person can include it from their accounts.
    /// </summary>
    /// <returns>The id of the account.</returns>
    Task<Result<Guid>> OpenGoalFundAsync(string goalName, string currency, CancellationToken cancellationToken);

    /// <summary>
    /// Moves money of the current person between one of their accounts and the fund of a goal, in either
    /// direction. Both accounts must have the same currency. The person cannot edit or void the movement by hand.
    /// </summary>
    /// <param name="sourceId">What in the goals this movement is: there is one movement per id.</param>
    /// <returns>The id of the operation.</returns>
    Task<Result<Guid>> MoveGoalMoneyAsync(Guid fromAccountId, Guid toAccountId, decimal amount, DateOnly occurredOn, string description, Guid sourceId, CancellationToken cancellationToken);

    /// <returns>The id of the operation.</returns>
    Task<Result<Guid>> PostTransactionAsync(LedgerTransactionRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Opens the account that holds the capital the current person puts into an investment. It starts empty and
    /// counts in their net worth; only the investments move it.
    /// </summary>
    /// <returns>The id of the account.</returns>
    Task<Result<Guid>> OpenInvestmentAccountAsync(string investmentName, string currency, CancellationToken cancellationToken);

    /// <summary>
    /// Moves money of the current person between one of their accounts and the account of an investment, in either
    /// direction. Both accounts must have the same currency. It is a transfer: neither an income nor an expense.
    /// </summary>
    /// <param name="sourceId">What in the investments this movement is: there is one movement per id.</param>
    /// <returns>The id of the operation.</returns>
    Task<Result<Guid>> MoveInvestmentMoneyAsync(Guid fromAccountId, Guid toAccountId, decimal amount, DateOnly occurredOn, string description, Guid sourceId, CancellationToken cancellationToken);
}

/// <summary>
/// What other modules read from the ledger. Every answer is about the current person in the current workspace:
/// nobody reaches the books of someone else through here.
/// </summary>
public interface ILedgerQueries
{
    /// <summary>Net worth with the movements up to a day, valued at the latest exchange rate.</summary>
    Task<LedgerNetWorth> GetNetWorthAsync(DateOnly asOf, CancellationToken cancellationToken);

    /// <summary>Income and expenses month by month. Every month of the range is present, also the empty ones.</summary>
    Task<LedgerFlow> GetFlowAsync(DateOnly from, DateOnly to, CancellationToken cancellationToken);

    Task<LedgerCategoryTotals> GetCategoryTotalsAsync(DateOnly from, DateOnly to, CancellationToken cancellationToken);

    /// <summary>The expenses and refunds of some categories in a period, newest first: they add up to their total. Subcategories are not added: name them.</summary>
    Task<IReadOnlyList<LedgerExpense>> GetExpensesAsync(IReadOnlyCollection<Guid> categoryIds, DateOnly from, DateOnly to, CancellationToken cancellationToken);

    /// <summary>The credit cards that owe something, each with the next day a payment is due, today included.</summary>
    Task<IReadOnlyList<LedgerCardDue>> GetCardDueDatesAsync(DateOnly today, CancellationToken cancellationToken);

    /// <summary>
    /// Every payment day and closing day of the cards in use between two days, owing or not, past or to come. Only the
    /// next payment, today included, carries what the card owes now: the others are dates, not amounts.
    /// </summary>
    Task<IReadOnlyList<LedgerCardDate>> GetCardCalendarAsync(DateOnly from, DateOnly to, DateOnly today, CancellationToken cancellationToken);

    /// <summary>An amount in the base currency at the latest rate; null when its currency has no rate.</summary>
    Task<decimal?> ToBaseAsync(string currency, decimal amount, CancellationToken cancellationToken);

    /// <summary>The accounts in use, with what each holds today.</summary>
    Task<IReadOnlyList<LedgerAccountBalance>> GetAccountBalancesAsync(CancellationToken cancellationToken);

    /// <summary>The latest income, expenses and transfers of a period, newest first.</summary>
    Task<IReadOnlyList<LedgerMovement>> GetRecentMovementsAsync(DateOnly from, DateOnly to, int count, CancellationToken cancellationToken);

    /// <summary>Every income, expense and transfer of a period, oldest first, up to <see cref="MaxExportedMovements"/>.</summary>
    Task<IReadOnlyList<LedgerMovement>> GetMovementsAsync(DateOnly from, DateOnly to, CancellationToken cancellationToken);

    /// <summary>The shops the expenses of a period went to, the one with most spent first. Refunds are left out.</summary>
    Task<LedgerMerchantTotals> GetMerchantTotalsAsync(DateOnly from, DateOnly to, int count, CancellationToken cancellationToken);

    /// <summary>The newest movements whose description, merchant or note contain the text.</summary>
    Task<IReadOnlyList<LedgerMovement>> SearchMovementsAsync(string text, int count, CancellationToken cancellationToken);

    /// <summary>The accounts in use whose name contains the text.</summary>
    Task<IReadOnlyList<LedgerAccountBalance>> SearchAccountsAsync(string text, int count, CancellationToken cancellationToken);

    const int MaxExportedMovements = 20_000;
}
