using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Ledger.Contracts.Events;

namespace PersonalFinance.Modules.Ledger.Domain;

/// <summary>The accounting mechanics of an operation. Closed: who originated it is a separate dimension.</summary>
public enum OperationKind
{
    Income,
    Expense,
    Refund,
    Transfer,
    Adjustment,
    OpeningBalance
}

public enum OperationStatus
{
    Pending,
    Confirmed,
    Voided
}

public enum EntryDirection
{
    In,
    Out
}

/// <summary>
/// The business fact a person sees as "a transaction". Its entries are what moves the balance of an account.
/// It is never deleted: voiding it takes it out of every sum and keeps it for the record.
/// </summary>
public sealed class Operation : AggregateRoot, IOwned
{
    private static readonly Error NotFound = Error.NotFound("ledger.transaction.not_found", "The transaction was not found.");

    public const int MaxDescriptionLength = 120;
    public const int MaxMerchantLength = 80;
    public const int MaxNoteLength = 500;
    public const int MaxVoidReasonLength = 200;
    public const int MaxTags = 10;

    private readonly List<Entry> _entries = [];
    private readonly List<OperationTag> _tags = [];

    private Operation()
    {
    }

    private Operation(Guid id) : base(id)
    {
    }

    public Guid WorkspaceId { get; private set; }

    public Guid OwnerUserId { get; private set; }

    public OperationKind Kind { get; private set; }

    public OperationStatus Status { get; private set; }

    /// <summary>The business date, in the person's calendar. Not an instant.</summary>
    public DateOnly OccurredOn { get; private set; }

    public string Description { get; private set; } = null!;

    public string? Merchant { get; private set; }

    public string? Note { get; private set; }

    /// <summary>A category of the person, by id: it belongs to another module.</summary>
    public Guid? CategoryId { get; private set; }

    /// <summary>Set when another module created the operation; that module is then the only one that changes it.</summary>
    public string? SourceModule { get; private set; }

    public string? SourceType { get; private set; }

    public Guid? SourceId { get; private set; }

    /// <summary>
    /// The goal whose savings paid this expense, by id: it belongs to another module. Unlike a source it does not lock
    /// the expense; the person edits or voids it like any other.
    /// </summary>
    public Guid? FundedByGoalId { get; private set; }

    /// <summary>
    /// The price in the currency something was sold in, when the account was charged in its own: US$ 15.49 of
    /// Netflix that the card charged as S/ 58.71. Only a reference; the amount that counts is the entry's.
    /// </summary>
    public decimal? OriginalAmount { get; private set; }

    public string? OriginalCurrency { get; private set; }

    /// <summary>
    /// Units of the base currency per unit of the account's that the person stated for this transaction, instead of
    /// the rate of their table for that day. Its entry is valued with it.
    /// </summary>
    public decimal? ManualFxRate { get; private set; }

    /// <summary>
    /// The other leg of a transfer between two books of the same person (ADR-023): each book keeps its own leg, with
    /// one entry, and voiding one voids the other. Null for any other operation.
    /// </summary>
    public Guid? CounterpartOperationId { get; private set; }

    /// <summary>One leg of a transfer between two books: its only entry is in this book, the other in the counterpart.</summary>
    public bool IsBookTransferLeg => CounterpartOperationId is not null;

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? VoidedAt { get; private set; }

    public string? VoidReason { get; private set; }

    public IReadOnlyCollection<Entry> Entries => _entries.AsReadOnly();

    public IReadOnlyCollection<OperationTag> Tags => _tags.AsReadOnly();

    /// <summary>Pending and confirmed operations count in balances; a voided one counts nowhere.</summary>
    public bool IsEffective => Status != OperationStatus.Voided;

    public bool IsTransaction => Kind is OperationKind.Income or OperationKind.Expense;

    /// <summary>The person can change it: an income, an expense or a transfer within one book, in force and registered by hand.</summary>
    public bool IsEditable => IsEffective && SourceModule is null && (IsTransaction || (Kind == OperationKind.Transfer && !IsBookTransferLeg));

    /// <summary>
    /// Says which module created the operation and for what. From then on only that module changes it: a person
    /// cannot edit or void it by hand, because something else depends on it staying as it is.
    /// </summary>
    public void AttributeTo(string module, string type, Guid id)
    {
        SourceModule = module;
        SourceType = type;
        SourceId = id;
    }

    /// <summary>It is of the person again, as if they had just registered it by hand.</summary>
    public void Release() => (SourceModule, SourceType, SourceId) = (null, null, null);

    /// <summary>Says the expense was paid with what was saved for a goal. Only an expense can be.</summary>
    public void MarkFundedByGoal(Guid goalId)
    {
        if (Kind == OperationKind.Expense)
        {
            FundedByGoalId = goalId;
        }
    }

    /// <summary>
    /// Tells the other modules that this income or expense was registered, edited or voided. Called once its
    /// entries are valued, so whoever reacts reads it as it stands. Any other kind of operation says nothing.
    /// </summary>
    public void Announce(LedgerOperationChange change)
    {
        if (IsTransaction && _entries is [var entry, ..])
        {
            Raise(new LedgerOperationChanged(Id, WorkspaceId, OwnerUserId, change, Kind == OperationKind.Expense, CategoryId, OccurredOn, entry.Amount, entry.Currency, Description, FundedByGoalId));
        }
    }

    /// <summary>An income or an expense on one account, as a person registers it.</summary>
    public static Result<Operation> PostTransaction(
        OperationKind kind, Account account, decimal amount, Guid categoryId, DateOnly occurredOn, string? description, string? merchant, string? note,
        bool pending, DateTimeOffset now) =>
        kind is OperationKind.Income or OperationKind.Expense
            ? Post(kind, account, amount, categoryId, occurredOn, description, merchant, note, pending, now)
            : Error.Validation("ledger.transaction.kind_invalid", "A transaction is either an income or an expense.");

    /// <summary>
    /// Money that comes back for an expense of a category, like what someone repays of a shared dinner. It
    /// enters the account and takes away from what the category spent: it is not an income.
    /// </summary>
    public static Result<Operation> PostRefund(Account account, decimal amount, Guid categoryId, DateOnly occurredOn, string? description, DateTimeOffset now) =>
        Post(OperationKind.Refund, account, amount, categoryId, occurredOn, description, null, null, false, now);

    private static Result<Operation> Post(
        OperationKind kind, Account account, decimal amount, Guid categoryId, DateOnly occurredOn, string? description, string? merchant, string? note,
        bool pending, DateTimeOffset now)
    {

        var open = account.EnsureMovedByHand();
        if (open.IsFailure)
        {
            return open.Error;
        }

        var text = Texts.Validate(description, merchant, note);
        if (text.IsFailure)
        {
            return text.Error;
        }

        var operation = new Operation(NewId())
        {
            WorkspaceId = account.WorkspaceId,
            OwnerUserId = account.OwnerUserId,
            Kind = kind,
            Status = pending ? OperationStatus.Pending : OperationStatus.Confirmed,
            OccurredOn = occurredOn,
            Description = text.Value.Description,
            Merchant = text.Value.Merchant,
            Note = text.Value.Note,
            CategoryId = categoryId,
            CreatedAt = now
        };
        var entry = Entry.Create(operation, account, kind == OperationKind.Expense ? EntryDirection.Out : EntryDirection.In, amount);
        if (entry.IsFailure)
        {
            return entry.Error;
        }

        operation._entries.Add(entry.Value);
        return operation;
    }

    /// <summary>
    /// Money moving between two accounts of the same person: one operation, one entry out and one in. It is
    /// neither an income nor an expense. Between two currencies the person states both amounts; nothing is converted.
    /// </summary>
    /// <param name="amountIn">What arrives. Required when the currencies differ; otherwise it is the amount that left.</param>
    public static Result<Operation> PostTransfer(
        Account from, Account to, decimal amountOut, decimal? amountIn, DateOnly occurredOn, string? description, string? note, DateTimeOffset now,
        bool byModule = false)
    {
        // The fund of a goal or the capital of an investment is one side of a transfer only when their module asks for it.
        if (!byModule && (from.IsManaged || to.IsManaged))
        {
            return from.IsManaged ? from.EnsureNotManaged().Error : to.EnsureNotManaged().Error;
        }

        var allowed = CheckTransfer(from, to, amountOut, amountIn);
        if (allowed.IsFailure)
        {
            return allowed.Error;
        }

        foreach (var account in new[] { from, to })
        {
            var open = account.EnsureOpen();
            if (open.IsFailure)
            {
                return open.Error;
            }
        }

        var text = Texts.Validate(string.IsNullOrWhiteSpace(description) ? "Transferencia" : description, null, note);
        if (text.IsFailure)
        {
            return text.Error;
        }

        var operation = new Operation(NewId())
        {
            WorkspaceId = from.WorkspaceId,
            OwnerUserId = from.OwnerUserId,
            Kind = OperationKind.Transfer,
            Status = OperationStatus.Confirmed,
            OccurredOn = occurredOn,
            Description = text.Value.Description,
            Note = text.Value.Note,
            CreatedAt = now
        };
        var leaving = Entry.Create(operation, from, EntryDirection.Out, amountOut);
        if (leaving.IsFailure)
        {
            return leaving.Error;
        }

        var arriving = Entry.Create(operation, to, EntryDirection.In, amountIn ?? amountOut);
        if (arriving.IsFailure)
        {
            return arriving.Error;
        }

        operation._entries.Add(leaving.Value);
        operation._entries.Add(arriving.Value);
        return operation;
    }

    /// <summary>The two accounts can be the sides of a transfer within one book, and the amounts agree with their currencies.</summary>
    private static Result CheckTransfer(Account from, Account to, decimal amountOut, decimal? amountIn)
    {
        if (from.Id == to.Id)
        {
            return Error.Validation("ledger.transfer.same_account", "A transfer needs two different accounts.");
        }

        if (from.OwnerUserId != to.OwnerUserId || from.WorkspaceId != to.WorkspaceId)
        {
            return Error.BusinessRule("ledger.transfer.different_owners", "Both accounts of a transfer belong to the same person.");
        }

        if (from.Currency != to.Currency)
        {
            return amountIn is null
                ? Error.Validation("ledger.transfer.destination_amount_required", "Between two currencies, state how much arrives in the destination account.")
                : Result.Success();
        }

        return amountIn is { } stated && stated != amountOut
            ? Error.Validation("ledger.transfer.amount_mismatch", "Between two accounts of the same currency, what arrives is what left.")
            : Result.Success();
    }

    /// <summary>
    /// Changes a transfer within one book in place: its accounts, amounts, date and texts. One another module
    /// registered belongs to it, and one between two books has its other leg in the other: neither is edited here.
    /// </summary>
    public Result EditTransfer(Account from, Account to, decimal amountOut, decimal? amountIn, DateOnly occurredOn, string? description, string? note)
    {
        if (SourceModule is not null)
        {
            return Error.BusinessRule("ledger.transaction.owned_by_module", "This movement was created by another part of the application and cannot be edited here.");
        }

        if (Kind != OperationKind.Transfer || IsBookTransferLeg)
        {
            return Error.BusinessRule("ledger.transfer.not_editable", "Only a transfer between two accounts of one book is edited here.");
        }

        return Status == OperationStatus.Voided
            ? Error.BusinessRule("ledger.transaction.voided", "A voided transaction cannot be edited.")
            : RewriteTransfer(from, to, amountOut, amountIn, occurredOn, description, note);
    }

    private Result RewriteTransfer(Account from, Account to, decimal amountOut, decimal? amountIn, DateOnly occurredOn, string? description, string? note)
    {
        var allowed = CheckTransfer(from, to, amountOut, amountIn);
        if (allowed.IsFailure)
        {
            return allowed;
        }

        var leaving = _entries.Single(entry => entry.Direction == EntryDirection.Out);
        var arriving = _entries.Single(entry => entry.Direction == EntryDirection.In);
        var arrives = amountIn ?? amountOut;
        foreach (var (entry, account, amount) in new[] { (leaving, from, amountOut), (arriving, to, arrives) })
        {
            // A side that moves to another account is a new entry there; an archived account takes none.
            var movable = entry.AccountId == account.Id ? account.EnsureNotManaged() : account.EnsureMovedByHand();
            var valid = movable.IsFailure ? movable : Entry.Validate(account, amount);
            if (valid.IsFailure)
            {
                return valid;
            }
        }

        var text = Texts.Validate(string.IsNullOrWhiteSpace(description) ? "Transferencia" : description, null, note);
        if (text.IsFailure)
        {
            return text.Error;
        }

        OccurredOn = occurredOn;
        Description = text.Value.Description;
        Note = text.Value.Note;
        leaving.Rewrite(from, EntryDirection.Out, amountOut, occurredOn);
        arriving.Rewrite(to, EntryDirection.In, arrives, occurredOn);
        return Result.Success();
    }

    /// <summary>
    /// Money moving between two books of the same person, like from their personal account to that of their business
    /// (ADR-023). Each book keeps one leg with one entry, linked to the other: in each it is neither an income nor an
    /// expense. Between two currencies the person states both amounts; nothing is converted.
    /// </summary>
    public static Result<(Operation Leaving, Operation Arriving)> PostBookTransfer(
        Account from, Account to, decimal amountOut, decimal? amountIn, DateOnly occurredOn, string? description, string? note, DateTimeOffset now)
    {
        var allowed = CheckBookTransfer(from, to, amountOut, amountIn);
        if (allowed.IsFailure)
        {
            return allowed.Error;
        }

        var text = Texts.Validate(string.IsNullOrWhiteSpace(description) ? "Transferencia entre libros" : description, null, note);
        if (text.IsFailure)
        {
            return text.Error;
        }

        var leaving = Leg(from, EntryDirection.Out, amountOut, occurredOn, text.Value.Description, text.Value.Note, now);
        if (leaving.IsFailure)
        {
            return leaving.Error;
        }

        var arriving = Leg(to, EntryDirection.In, amountIn ?? amountOut, occurredOn, text.Value.Description, text.Value.Note, now);
        if (arriving.IsFailure)
        {
            return arriving.Error;
        }

        leaving.Value.CounterpartOperationId = arriving.Value.Id;
        arriving.Value.CounterpartOperationId = leaving.Value.Id;
        return (leaving.Value, arriving.Value);
    }

    /// <summary>The two accounts can take a transfer between books of these amounts: both by hand, of one person, in two open books.</summary>
    private static Result CheckBookTransfer(Account from, Account to, decimal amountOut, decimal? amountIn)
    {
        if (from.IsManaged || to.IsManaged)
        {
            return from.IsManaged ? from.EnsureNotManaged() : to.EnsureNotManaged();
        }

        if (from.OwnerUserId != to.OwnerUserId)
        {
            return Error.BusinessRule("ledger.transfer.different_owners", "Both accounts of a transfer belong to the same person.");
        }

        if (from.WorkspaceId == to.WorkspaceId)
        {
            return Error.BusinessRule("ledger.transfer.same_book", "Both accounts are in the same book: register a transfer between them.");
        }

        var open = from.EnsureOpen();
        if (open.IsFailure)
        {
            return open;
        }

        open = to.EnsureOpen();
        if (open.IsFailure)
        {
            return open;
        }

        if (from.Currency != to.Currency)
        {
            return amountIn is null
                ? Error.Validation("ledger.transfer.destination_amount_required", "Between two currencies, state how much arrives in the destination account.")
                : Result.Success();
        }

        return amountIn is { } stated && stated != amountOut
            ? Error.Validation("ledger.transfer.amount_mismatch", "Between two accounts of the same currency, what arrives is what left.")
            : Result.Success();
    }

    private static Result<Operation> Leg(Account account, EntryDirection direction, decimal amount, DateOnly occurredOn, string description, string? note, DateTimeOffset now)
    {
        var operation = new Operation(NewId())
        {
            WorkspaceId = account.WorkspaceId,
            OwnerUserId = account.OwnerUserId,
            Kind = OperationKind.Transfer,
            Status = OperationStatus.Confirmed,
            OccurredOn = occurredOn,
            Description = description,
            Note = note,
            CreatedAt = now
        };
        var entry = Entry.Create(operation, account, direction, amount);
        if (entry.IsFailure)
        {
            return entry.Error;
        }

        operation._entries.Add(entry.Value);
        return operation;
    }

    /// <summary>Voids the other leg of a transfer between books, because its counterpart was voided.</summary>
    public Result VoidAsCounterpartOf(Operation leg, string? reason, DateTimeOffset now) =>
        CounterpartOperationId == leg.Id && leg.CounterpartOperationId == Id
            ? VoidCore(reason, now)
            : NotFound;

    /// <summary>The balance an account starts with. It is an entry like any other, so the balance is still only a sum.</summary>
    public static Result<Operation> OpenBalance(Account account, decimal balance, DateOnly occurredOn, DateTimeOffset now) =>
        Single(OperationKind.OpeningBalance, account, balance, occurredOn, "Saldo inicial", now);

    /// <summary>Corrects a balance by the difference to the real one. It never overwrites anything.</summary>
    public static Result<Operation> Adjust(Account account, decimal difference, DateOnly occurredOn, DateTimeOffset now) =>
        Single(OperationKind.Adjustment, account, difference, occurredOn, "Ajuste de saldo", now);

    /// <summary>
    /// Changes a transaction in place. The caller records the before and after in the audit trail. An operation
    /// another module created is not edited here: its amounts belong to that module.
    /// </summary>
    public Result Edit(
        OperationKind kind, Account account, decimal amount, Guid categoryId, DateOnly occurredOn, string? description, string? merchant, string? note)
    {
        var editable = EnsureOwnTransaction("edited");
        return editable.IsFailure ? editable : RewriteTransaction(kind, account, amount, categoryId, occurredOn, description, merchant, note);
    }

    private Result RewriteTransaction(
        OperationKind kind, Account account, decimal amount, Guid categoryId, DateOnly occurredOn, string? description, string? merchant, string? note)
    {
        if (kind is not (OperationKind.Income or OperationKind.Expense))
        {
            return Error.Validation("ledger.transaction.kind_invalid", "A transaction is either an income or an expense.");
        }

        var text = Texts.Validate(description, merchant, note);
        if (text.IsFailure)
        {
            return text.Error;
        }

        var current = _entries.Single();
        var direction = kind == OperationKind.Income ? EntryDirection.In : EntryDirection.Out;
        if (current.AccountId != account.Id)
        {
            // Moving to another account is a new entry there; an archived account takes none.
            var open = account.EnsureMovedByHand();
            if (open.IsFailure)
            {
                return open;
            }
        }

        var valid = Entry.Validate(account, amount);
        if (valid.IsFailure)
        {
            return valid;
        }

        Kind = kind;
        OccurredOn = occurredOn;
        Description = text.Value.Description;
        Merchant = text.Value.Merchant;
        Note = text.Value.Note;
        CategoryId = categoryId;
        current.Rewrite(account, direction, amount, occurredOn);
        return Result.Success();
    }

    /// <summary>Moves an income or expense that a module registered to another account, amount or date, asked by that same module.</summary>
    public Result RewriteFor(string module, Account account, decimal amount, DateOnly occurredOn)
    {
        if (SourceModule != module || !IsTransaction || !IsEffective)
        {
            return NotFound;
        }

        var entry = _entries.Single();
        var movable = entry.AccountId == account.Id ? Result.Success() : account.EnsureMovedByHand();
        var valid = movable.IsFailure ? movable : Entry.Validate(account, amount);
        if (valid.IsFailure)
        {
            return valid;
        }

        OccurredOn = occurredOn;
        entry.Rewrite(account, entry.Direction, amount, occurredOn);
        return Result.Success();
    }

    /// <summary>
    /// Writes again a movement a module registered, with what that module says it is now: an income or an expense as
    /// either of them, a transfer as a transfer and an opening balance as one. Asked by that same module.
    /// </summary>
    /// <param name="counter">Where a transfer arrives.</param>
    /// <param name="amount">Positive. For an opening balance it carries its sign.</param>
    /// <param name="categoryId">Required for an income or an expense.</param>
    public Result RewriteAs(
        string module, OperationKind kind, Account account, Account? counter, decimal amount, decimal? counterAmount, Guid? categoryId, DateOnly occurredOn,
        string description, string? note)
    {
        if (SourceModule != module || !IsEffective)
        {
            return NotFound;
        }

        if (IsTransaction && categoryId is { } category)
        {
            return RewriteTransaction(kind, account, amount, category, occurredOn, description, Merchant, note);
        }

        if (kind == Kind && kind == OperationKind.Transfer && counter is not null)
        {
            return RewriteTransfer(account, counter, amount, counterAmount, occurredOn, description, note);
        }

        return kind == Kind && kind == OperationKind.OpeningBalance
            ? RewriteOpeningBalance(account, amount, occurredOn)
            : Error.BusinessRule("ledger.transaction.kind_invalid", "A movement does not become one of another kind. Void it and register the other.");
    }

    private Result RewriteOpeningBalance(Account account, decimal balance, DateOnly occurredOn)
    {
        var entry = _entries.Single();
        var movable = entry.AccountId == account.Id ? account.EnsureNotManaged() : account.EnsureMovedByHand();
        var valid = movable.IsFailure ? movable : Entry.Validate(account, Math.Abs(balance));
        if (valid.IsFailure)
        {
            return valid;
        }

        OccurredOn = occurredOn;
        entry.Rewrite(account, balance >= 0 ? EntryDirection.In : EntryDirection.Out, Math.Abs(balance), occurredOn);
        return Result.Success();
    }

    /// <summary>Puts back in force a movement a module registered and had voided, asked by that same module.</summary>
    public Result RestoreFor(string module)
    {
        if (SourceModule != module)
        {
            return NotFound;
        }

        if (Status == OperationStatus.Voided)
        {
            (Status, VoidedAt, VoidReason) = (OperationStatus.Confirmed, null, null);
            _entries.ForEach(entry => entry.Include());
        }

        return Result.Success();
    }

    public Result Confirm()
    {
        if (Status != OperationStatus.Pending)
        {
            return Error.BusinessRule("ledger.transaction.not_pending", "Only a pending transaction can be confirmed.");
        }

        Status = OperationStatus.Confirmed;
        return Result.Success();
    }

    public Result Void(string? reason, DateTimeOffset now) =>
        SourceModule is not null
            ? Error.BusinessRule("ledger.transaction.owned_by_module", "This movement was created by another part of the application and is voided from there.")
            : VoidCore(reason, now);

    /// <summary>Voids a movement that a module registered, asked by that same module.</summary>
    public Result VoidFor(string module, string? reason, DateTimeOffset now) =>
        SourceModule == module ? VoidCore(reason, now) : NotFound;

    private Result VoidCore(string? reason, DateTimeOffset now)
    {
        var normalized = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (normalized is { Length: > MaxVoidReasonLength })
        {
            return Error.Validation("ledger.transaction.void_reason_invalid", $"The reason can have at most {MaxVoidReasonLength} characters.");
        }

        if (Status == OperationStatus.Voided)
        {
            return Result.Success();
        }

        Status = OperationStatus.Voided;
        VoidedAt = now;
        VoidReason = normalized;
        _entries.ForEach(entry => entry.Exclude());
        return Result.Success();
    }

    /// <summary>States what the transaction cost in the currency it was priced in, or clears it with two nulls.</summary>
    public Result PriceIn(decimal? amount, string? currency)
    {
        if (amount is null && string.IsNullOrWhiteSpace(currency))
        {
            (OriginalAmount, OriginalCurrency) = (null, null);
            return Result.Success();
        }

        if (!IsTransaction)
        {
            return Error.Validation("ledger.transaction.original_price_invalid", "Only an income or an expense has a price in another currency.");
        }

        if (amount is null || string.IsNullOrWhiteSpace(currency))
        {
            return Error.Validation("ledger.transaction.original_price_incomplete", "State both the price and its currency.");
        }

        var priced = BuildingBlocks.Domain.Currency.From(currency);
        if (priced.IsFailure)
        {
            return priced.Error;
        }

        if (priced.Value.Code == _entries.Single().Currency)
        {
            return Error.Validation("ledger.transaction.original_currency_same", "A price in the currency of the account is just the amount.");
        }

        if (amount <= 0)
        {
            return Error.Validation("ledger.amount_invalid", "The amount must be greater than zero.");
        }

        var money = Money.Create(amount.Value, priced.Value);
        if (money.IsFailure)
        {
            return money.Error;
        }

        (OriginalAmount, OriginalCurrency) = (amount, priced.Value.Code);
        return Result.Success();
    }

    /// <summary>
    /// Values the transaction at a rate the person states, like the one the bank applied; null goes back to the rate
    /// of their table. Only an amount in a currency other than the base one has a rate.
    /// </summary>
    public Result UseRate(decimal? rate, string? baseCurrency)
    {
        if (rate is null)
        {
            ManualFxRate = null;
            return Result.Success();
        }

        if (!IsTransaction || baseCurrency is null || _entries.Single().Currency == baseCurrency)
        {
            return Error.Validation("ledger.transaction.fx_rate_not_needed", "Only an amount in a currency other than the base one has an exchange rate.");
        }

        if (rate <= 0 || rate > ExchangeRate.MaxRate || decimal.Round(rate.Value, ExchangeRate.MaxDecimals) != rate)
        {
            return Error.Validation(
                "ledger.transaction.fx_rate_invalid", $"An exchange rate is greater than zero and has at most {ExchangeRate.MaxDecimals} decimal places.");
        }

        ManualFxRate = rate;
        return Result.Success();
    }

    public Result SetTags(IReadOnlyCollection<Guid> tagIds)
    {
        var editable = EnsureOwnTransaction("tagged");
        return editable.IsFailure ? editable : ReplaceTags(tagIds);
    }

    /// <summary>The tags of an income or an expense a module registered, asked by that same module.</summary>
    public Result SetTagsFor(string module, IReadOnlyCollection<Guid> tagIds) =>
        SourceModule == module && IsTransaction ? ReplaceTags(tagIds) : NotFound;

    private Result ReplaceTags(IReadOnlyCollection<Guid> tagIds)
    {
        var distinct = tagIds.Distinct().ToList();
        if (distinct.Count > MaxTags)
        {
            return Error.Validation("ledger.transaction.too_many_tags", $"A transaction can have at most {MaxTags} tags.");
        }

        _tags.RemoveAll(tag => !distinct.Contains(tag.TagId));
        _tags.AddRange(distinct.Where(tagId => _tags.All(tag => tag.TagId != tagId)).Select(tagId => new OperationTag(tagId)));
        return Result.Success();
    }

    private static Result<Operation> Single(OperationKind kind, Account account, decimal signedAmount, DateOnly occurredOn, string description, DateTimeOffset now)
    {
        var open = account.EnsureMovedByHand();
        if (open.IsFailure)
        {
            return open.Error;
        }

        var operation = new Operation(NewId())
        {
            WorkspaceId = account.WorkspaceId,
            OwnerUserId = account.OwnerUserId,
            Kind = kind,
            Status = OperationStatus.Confirmed,
            OccurredOn = occurredOn,
            Description = description,
            CreatedAt = now
        };
        var entry = Entry.Create(operation, account, signedAmount >= 0 ? EntryDirection.In : EntryDirection.Out, Math.Abs(signedAmount));
        if (entry.IsFailure)
        {
            return entry.Error;
        }

        operation._entries.Add(entry.Value);
        return operation;
    }

    private Result EnsureOwnTransaction(string verb)
    {
        if (!IsTransaction)
        {
            return Error.BusinessRule("ledger.transaction.not_editable", $"Only an income or an expense can be {verb}. Void this movement and register it again.");
        }

        if (SourceModule is not null)
        {
            return Error.BusinessRule("ledger.transaction.owned_by_module", $"This movement was created by another part of the application and cannot be {verb} here.");
        }

        return Status == OperationStatus.Voided
            ? Error.BusinessRule("ledger.transaction.voided", $"A voided transaction cannot be {verb}.")
            : Result.Success();
    }

    private static class Texts
    {
        public static Result<(string Description, string? Merchant, string? Note)> Validate(string? description, string? merchant, string? note)
        {
            var validDescription = (description ?? string.Empty).Trim();
            if (validDescription.Length is 0 or > MaxDescriptionLength)
            {
                return Error.Validation("ledger.transaction.description_invalid", $"The description must have between 1 and {MaxDescriptionLength} characters.");
            }

            var validMerchant = string.IsNullOrWhiteSpace(merchant) ? null : merchant.Trim();
            if (validMerchant is { Length: > MaxMerchantLength })
            {
                return Error.Validation("ledger.transaction.merchant_invalid", $"The merchant can have at most {MaxMerchantLength} characters.");
            }

            var validNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
            if (validNote is { Length: > MaxNoteLength })
            {
                return Error.Validation("ledger.transaction.note_invalid", $"The note can have at most {MaxNoteLength} characters.");
            }

            return (validDescription, validMerchant, validNote);
        }
    }
}

/// <summary>
/// One movement on one account, in that account's currency. The amount is positive and the direction explicit.
/// It repeats the owner, the date and whether it counts from its operation, so a balance is one indexed sum
/// over this table alone, filtered by owner like everything private.
/// </summary>
public sealed class Entry : Entity, IOwned
{
    private Entry()
    {
    }

    private Entry(Guid id) : base(id)
    {
    }

    public Guid OperationId { get; private set; }

    public Guid AccountId { get; private set; }

    public Guid WorkspaceId { get; private set; }

    public Guid OwnerUserId { get; private set; }

    public EntryDirection Direction { get; private set; }

    public decimal Amount { get; private set; }

    public string Currency { get; private set; } = null!;

    /// <summary>Computed by the database: the amount, negative when the direction is out.</summary>
    public decimal SignedAmount { get; private set; }

    public DateOnly OccurredOn { get; private set; }

    public bool IsEffective { get; private set; }

    // What the entry was worth in the workspace's base currency when it was registered, so a report of a past
    // month does not change when the rate does. Empty for an entry already in the base currency, and for one
    // registered when the person had no rate for its date: reports value that one at the latest rate.
    public decimal? BaseAmount { get; private set; }

    public decimal? FxRate { get; private set; }

    public DateOnly? FxRateDate { get; private set; }

    internal static Result<Entry> Create(Operation operation, Account account, EntryDirection direction, decimal amount)
    {
        var valid = Validate(account, amount);
        if (valid.IsFailure)
        {
            return valid.Error;
        }

        return new Entry(NewId())
        {
            OperationId = operation.Id,
            AccountId = account.Id,
            WorkspaceId = operation.WorkspaceId,
            OwnerUserId = operation.OwnerUserId,
            Direction = direction,
            Amount = amount,
            Currency = account.Currency,
            OccurredOn = operation.OccurredOn,
            IsEffective = operation.IsEffective
        };
    }

    internal void Rewrite(Account account, EntryDirection direction, decimal amount, DateOnly occurredOn)
    {
        AccountId = account.Id;
        Currency = account.Currency;
        Direction = direction;
        Amount = amount;
        OccurredOn = occurredOn;
    }

    internal void Exclude() => IsEffective = false;

    internal void Include() => IsEffective = true;

    /// <summary>Records what the entry is worth in the base currency, at the rate that applied on its date.</summary>
    /// <param name="rate">Null when there is nothing to record: the entry is in the base currency, or no rate applies.</param>
    internal void ValueWith(ExchangeRate? rate)
    {
        BaseAmount = rate?.Convert(Amount);
        FxRate = rate?.Rate;
        FxRateDate = rate?.AsOf;
    }

    /// <summary>Records what the entry is worth in the base currency at a rate the person stated for it.</summary>
    internal void ValueAt(decimal rate, string baseCurrency)
    {
        BaseAmount = decimal.Round(Amount * rate, BuildingBlocks.Domain.Currency.From(baseCurrency).Value.MinorUnits, MidpointRounding.AwayFromZero);
        FxRate = rate;
        FxRateDate = OccurredOn;
    }

    internal static Result Validate(Account account, decimal amount)
    {
        if (amount <= 0)
        {
            return Error.Validation("ledger.amount_invalid", "The amount must be greater than zero.");
        }

        var currency = BuildingBlocks.Domain.Currency.From(account.Currency).Value;
        var money = Money.Create(amount, currency);
        if (money.IsFailure)
        {
            return money.Error;
        }

        return amount > 999_999_999_999.99m ? Error.Validation("ledger.amount_invalid", "The amount is too large.") : Result.Success();
    }
}

/// <summary>One tag of an operation, by id: tags belong to the Categories module.</summary>
public sealed class OperationTag
{
    private OperationTag()
    {
    }

    internal OperationTag(Guid tagId)
    {
        TagId = tagId;
    }

    public Guid TagId { get; private set; }
}
