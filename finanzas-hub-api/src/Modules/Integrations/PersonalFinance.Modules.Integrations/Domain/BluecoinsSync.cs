using PersonalFinance.BuildingBlocks.Domain;

namespace PersonalFinance.Modules.Integrations.Domain;

/// <summary>
/// The Bluecoins of a person next to their books: which account and which category of theirs each one of Bluecoins is,
/// and up to which copy it was brought. There is one per person and book, and its row is what two synchronisations at
/// once take turns on.
/// </summary>
public sealed class BluecoinsSync : AggregateRoot, IOwned
{
    private readonly List<BluecoinsAccountMap> _accounts = [];
    private readonly List<BluecoinsCategoryMap> _categories = [];

    private BluecoinsSync()
    {
    }

    private BluecoinsSync(Guid id) : base(id)
    {
    }

    public Guid WorkspaceId { get; private set; }

    public Guid OwnerUserId { get; private set; }

    /// <summary>When the last copy that was brought was made. An older one is refused: it would undo what came after.</summary>
    public DateTimeOffset? CopiedAt { get; private set; }

    public DateTimeOffset? SyncedAt { get; private set; }

    /// <summary>The currency Bluecoins keeps every amount in. Only accounts in it can be written there.</summary>
    public string? BaseCurrency { get; private set; }

    public IReadOnlyCollection<BluecoinsAccountMap> Accounts => _accounts.AsReadOnly();

    public IReadOnlyCollection<BluecoinsCategoryMap> Categories => _categories.AsReadOnly();

    public static BluecoinsSync Start(Guid workspaceId, Guid ownerUserId) => new(NewId()) { WorkspaceId = workspaceId, OwnerUserId = ownerUserId };

    /// <summary>Says which account of the person one of Bluecoins is; null takes it back. By its id: a name may change.</summary>
    public Result MapAccount(long externalId, Guid? accountId)
    {
        if (accountId is not null && _accounts.Any(other => other.AccountId == accountId && other.ExternalId != externalId))
        {
            return Error.Conflict("bluecoins.account_taken", "That account is already another account of Bluecoins.");
        }

        _accounts.RemoveAll(account => account.ExternalId == externalId && account.AccountId != accountId);
        if (accountId is { } chosen && _accounts.All(account => account.ExternalId != externalId))
        {
            _accounts.Add(new BluecoinsAccountMap(externalId, chosen));
        }

        return Result.Success();
    }

    /// <summary>Says which category of the person one of Bluecoins is. There, the same one may have income and expenses.</summary>
    public void MapCategory(long externalId, bool isIncome, Guid? categoryId)
    {
        _categories.RemoveAll(category => category.ExternalId == externalId && category.IsIncome == isIncome && category.CategoryId != categoryId);
        if (categoryId is { } chosen && _categories.All(category => category.ExternalId != externalId || category.IsIncome != isIncome))
        {
            _categories.Add(new BluecoinsCategoryMap(externalId, isIncome, chosen));
        }
    }

    public Guid? AccountOf(long? externalId) => _accounts.FirstOrDefault(account => account.ExternalId == externalId)?.AccountId;

    public Guid? CategoryOf(long? externalId, bool isIncome) =>
        _categories.FirstOrDefault(category => category.ExternalId == externalId && category.IsIncome == isIncome)?.CategoryId;

    public Result Bring(DateTimeOffset copiedAt, string baseCurrency, DateTimeOffset now)
    {
        if (copiedAt > now.AddHours(1))
        {
            // Taking it for good would refuse every true copy until that day.
            return Error.Validation("bluecoins.copy_date_invalid", "The copy cannot be from the future.");
        }

        if (copiedAt < CopiedAt)
        {
            return Error.Conflict("bluecoins.copy_older", "A newer copy was already synchronised.");
        }

        (CopiedAt, SyncedAt, BaseCurrency) = (copiedAt, now, baseCurrency);
        return Result.Success();
    }
}

public sealed class BluecoinsAccountMap
{
    private BluecoinsAccountMap()
    {
    }

    internal BluecoinsAccountMap(long externalId, Guid accountId) => (Id, ExternalId, AccountId) = (Guid.CreateVersion7(), externalId, accountId);

    public Guid Id { get; private set; }

    public long ExternalId { get; private set; }

    public Guid AccountId { get; private set; }
}

public sealed class BluecoinsCategoryMap
{
    private BluecoinsCategoryMap()
    {
    }

    internal BluecoinsCategoryMap(long externalId, bool isIncome, Guid categoryId) =>
        (Id, ExternalId, IsIncome, CategoryId) = (Guid.CreateVersion7(), externalId, isIncome, categoryId);

    public Guid Id { get; private set; }

    public long ExternalId { get; private set; }

    public bool IsIncome { get; private set; }

    public Guid CategoryId { get; private set; }
}

/// <summary>A movement of Bluecoins and the operation of the ledger it is. Its id is what the operation has as its source.</summary>
public sealed class BluecoinsLink : Entity, IOwned
{
    private BluecoinsLink()
    {
    }

    private BluecoinsLink(Guid id) : base(id)
    {
    }

    public Guid WorkspaceId { get; private set; }

    public Guid OwnerUserId { get; private set; }

    /// <summary>The id Bluecoins gives it. For a transfer, that of the half the money left from.</summary>
    public long ExternalId { get; private set; }

    /// <summary>The other half of a transfer: when it is turned around, that is the one the money leaves from.</summary>
    public long? CounterExternalId { get; private set; }

    /// <summary>An operation of the ledger, by id: it belongs to another module.</summary>
    public Guid OperationId { get; private set; }

    public ImportKind Kind { get; private set; }

    /// <summary>What was last written of it, hashed: the same one means there is nothing to do.</summary>
    public string Fingerprint { get; private set; } = null!;

    /// <summary>Deleted in Bluecoins, and so voided here.</summary>
    public bool IsVoided { get; private set; }

    /// <summary>Since when a copy does not bring it, which Bluecoins does not do by itself. It is not voided: a person looks at it.</summary>
    public DateTimeOffset? MissingSince { get; private set; }

    /// <summary>It was registered here and the phone has not shown yet that it has it.</summary>
    public bool IsAwaiting { get; private set; }

    /// <summary>When it was put in the copy of the cloud. Null while it waits for its turn, also again if the phone wrote over it.</summary>
    public DateTimeOffset? SentAt { get; private set; }

    public static BluecoinsLink Create(
        Guid workspaceId, Guid ownerUserId, long externalId, long? counterExternalId, ImportKind kind, string fingerprint) => new(NewId())
    {
        WorkspaceId = workspaceId,
        OwnerUserId = ownerUserId,
        ExternalId = externalId,
        CounterExternalId = counterExternalId,
        Kind = kind,
        Fingerprint = fingerprint
    };

    /// <summary>One that goes from here to Bluecoins, with the id it will have there.</summary>
    public static BluecoinsLink Outgoing(
        Guid workspaceId, Guid ownerUserId, long externalId, long? counterExternalId, ImportKind kind, string fingerprint, Guid operationId)
    {
        var link = Create(workspaceId, ownerUserId, externalId, counterExternalId, kind, fingerprint);
        (link.OperationId, link.IsAwaiting) = (operationId, true);
        return link;
    }

    public void PointTo(Guid operationId) => OperationId = operationId;

    public void Sent(DateTimeOffset now) => SentAt = now;

    /// <summary>A copy the phone made does not bring it: it kept its own, so it is sent again.</summary>
    public void Overwritten() => SentAt = null;

    /// <summary>The phone has it. From now on it is like any other.</summary>
    public void Arrived() => IsAwaiting = false;

    public void Written(long externalId, long? counterExternalId, ImportKind kind, string fingerprint) =>
        (ExternalId, CounterExternalId, Kind, Fingerprint, IsVoided, MissingSince) = (externalId, counterExternalId, kind, fingerprint, false, null);

    public void Voided() => (IsVoided, MissingSince) = (true, null);

    public void Found() => MissingSince = null;

    public void Missing(DateTimeOffset now) => MissingSince ??= now;

    /// <summary>An income and an expense can become each other; a transfer or an opening balance only stays what it is.</summary>
    public bool CanBecome(ImportKind kind) =>
        kind == Kind || (kind is ImportKind.Income or ImportKind.Expense && Kind is ImportKind.Income or ImportKind.Expense);
}
