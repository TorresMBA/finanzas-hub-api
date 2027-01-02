using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PersonalFinance.Modules.Integrations.Domain;
using PersonalFinance.Modules.Ledger.Contracts;

namespace PersonalFinance.Modules.Integrations.Application;

/// <summary>What a copy of Bluecoins asks of one movement.</summary>
public enum BluecoinsChangeKind
{
    Unchanged,
    New,
    Edited,

    /// <summary>Deleted in Bluecoins: it is voided, not erased.</summary>
    Voided,

    /// <summary>Deleted before and back again.</summary>
    Restored,

    /// <summary>New there, and here there is one like it registered some other way. The person says whether they are the same.</summary>
    Matched,

    /// <summary>It cannot be taken yet, and says why. It does not stop the others.</summary>
    Pending,

    /// <summary>The copy no longer brings it, which is not how Bluecoins deletes: it waits for the person.</summary>
    Missing,

    /// <summary>It was sent from here and the phone wrote over it with its own copy: it is sent again.</summary>
    ToSend
}

/// <summary>Why a movement waits.</summary>
public enum BluecoinsPendingReason
{
    NeedsAccount,
    NeedsCategory,

    /// <summary>The account chosen for it is in another currency.</summary>
    CurrencyMismatch,

    /// <summary>Bluecoins says something of it that is not understood, or half a transfer was deleted.</summary>
    Unreadable,

    /// <summary>The account already has an opening balance here. Two would count it twice.</summary>
    OpeningBalanceExists,

    /// <summary>There is one like it that a goal, an investment or a shared expense depends on.</summary>
    UsedElsewhere,

    /// <summary>The ledger refused it.</summary>
    Refused
}

/// <summary>One movement of the copy and what is to be done with it.</summary>
/// <param name="Movement">Null for one the copy does not bring.</param>
/// <param name="Link">Null for one that was never here.</param>
/// <param name="Item">What it is here. Null when it waits or is not to be written.</param>
/// <param name="MatchId">The operation that is like it.</param>
public sealed record BluecoinsChange(
    BluecoinsChangeKind Kind, BluecoinsMovement? Movement, BluecoinsLink? Link, LedgerImportItem? Item = null, string Fingerprint = "", Guid? MatchId = null,
    BluecoinsPendingReason? Reason = null);

/// <summary>
/// Compares a copy with what was brought before. It decides and writes nothing, so what a person sees beforehand and
/// what is done afterwards come out of the same rules.
/// </summary>
public sealed class BluecoinsPlanner(
    BluecoinsSync sync, IReadOnlyList<BluecoinsLink> links, IReadOnlyDictionary<Guid, string> currencies, IReadOnlyList<LedgerUnsyncedMovement> unsynced)
{
    /// <summary>The same as many times as there is one: two equal movements on one day are still two.</summary>
    private readonly Dictionary<MatchKey, Queue<LedgerUnsyncedMovement>> _unsynced =
        unsynced.GroupBy(MatchKey.Of).ToDictionary(group => group.Key, group => new Queue<LedgerUnsyncedMovement>(group.OrderByDescending(movement => movement.CanBeAdopted)));

    private readonly HashSet<Guid> _opened = unsynced.Where(movement => movement.Kind == LedgerImportKind.OpeningBalance).Select(movement => movement.AccountId).ToHashSet();

    public List<BluecoinsChange> Plan(BluecoinsBackup backup)
    {
        var claimed = Claim(backup.Movements);
        var found = claimed.Values.ToHashSet();
        var changes = new List<BluecoinsChange>(backup.Movements.Count);
        foreach (var movement in backup.Movements)
        {
            if (claimed.TryGetValue(movement.Id, out var link))
            {
                changes.Add(Known(movement, link));
            }
            else if (!movement.IsDeleted)
            {
                changes.Add(Unknown(movement));
            }
        }

        changes.AddRange(links.Where(link => !link.IsVoided && !found.Contains(link)).Select(link => new BluecoinsChange(link.IsAwaiting ? BluecoinsChangeKind.ToSend : BluecoinsChangeKind.Missing, null, link)));
        return changes;
    }

    /// <summary>
    /// Which movement each link is. A transfer is known by either half, because turning it around changes the one it is
    /// named after. What is in force goes first: one half deleted says nothing while the other is still there.
    /// </summary>
    private Dictionary<long, BluecoinsLink> Claim(IReadOnlyList<BluecoinsMovement> movements)
    {
        var byId = links.ToDictionary(link => link.ExternalId);
        var byCounter = links.Where(link => link.CounterExternalId is not null).GroupBy(link => link.CounterExternalId!.Value).ToDictionary(group => group.Key, group => group.First());
        BluecoinsLink? LinkOf(long? id) => id is not { } known ? null : byId.GetValueOrDefault(known) ?? byCounter.GetValueOrDefault(known);

        var (claimed, taken) = (new Dictionary<long, BluecoinsLink>(), new HashSet<BluecoinsLink>());
        foreach (var movement in movements.OrderBy(movement => movement.IsDeleted).ThenBy(movement => !byId.ContainsKey(movement.Id)))
        {
            if ((LinkOf(movement.Id) ?? LinkOf(movement.CounterId)) is { } link && taken.Add(link))
            {
                claimed[movement.Id] = link;
            }
        }

        return claimed;
    }

    /// <summary>What a movement of the copy is here, hashed as it is for its link. Null when it cannot be taken.</summary>
    public string? FingerprintOf(BluecoinsMovement movement) => Resolve(movement) is ({ } item, null) ? FingerprintOf(item) : null;

    private BluecoinsChange Known(BluecoinsMovement movement, BluecoinsLink link)
    {
        if (movement.IsDeleted)
        {
            return new BluecoinsChange(link.IsVoided ? BluecoinsChangeKind.Unchanged : BluecoinsChangeKind.Voided, movement, link);
        }

        var (item, reason) = Resolve(movement);
        var fingerprint = item is null ? string.Empty : FingerprintOf(item);
        if (item is not null && !link.IsVoided && link.Fingerprint == fingerprint)
        {
            // Told apart before looking at the account: one that was archived since does not make it pending.
            return new BluecoinsChange(BluecoinsChangeKind.Unchanged, movement, link, item, fingerprint);
        }

        reason ??= item is null ? null : CurrencyIssue(movement, item);
        if (reason is not null)
        {
            return new BluecoinsChange(BluecoinsChangeKind.Pending, movement, link, Reason: reason);
        }

        return new BluecoinsChange(link.IsVoided ? BluecoinsChangeKind.Restored : BluecoinsChangeKind.Edited, movement, link, item, fingerprint);
    }

    private BluecoinsChange Unknown(BluecoinsMovement movement)
    {
        var (item, reason) = Resolve(movement);
        reason ??= item is null ? null : CurrencyIssue(movement, item);
        if (reason is not null || item is null)
        {
            return new BluecoinsChange(BluecoinsChangeKind.Pending, movement, null, Reason: reason);
        }

        if (_unsynced.TryGetValue(MatchKey.Of(item), out var alike) && alike.TryDequeue(out var match))
        {
            return match.CanBeAdopted
                ? new BluecoinsChange(BluecoinsChangeKind.Matched, movement, null, item, FingerprintOf(item), match.OperationId)
                : new BluecoinsChange(BluecoinsChangeKind.Pending, movement, null, Reason: BluecoinsPendingReason.UsedElsewhere);
        }

        return item.Kind == LedgerImportKind.OpeningBalance && _opened.Contains(item.AccountId)
            ? new BluecoinsChange(BluecoinsChangeKind.Pending, movement, null, Reason: BluecoinsPendingReason.OpeningBalanceExists)
            : new BluecoinsChange(BluecoinsChangeKind.New, movement, null, item, FingerprintOf(item));
    }

    private (LedgerImportItem? Item, BluecoinsPendingReason? Reason) Resolve(BluecoinsMovement movement)
    {
        if (movement.Issue is not null || movement.OccurredOn is not { } day)
        {
            return (null, BluecoinsPendingReason.Unreadable);
        }

        var isTransfer = movement.Kind == ImportKind.Transfer;
        var counterId = isTransfer ? sync.AccountOf(movement.CounterAccountId) : null;
        if (sync.AccountOf(movement.AccountId) is not { } accountId || (isTransfer && counterId is null))
        {
            return (null, BluecoinsPendingReason.NeedsAccount);
        }

        var isTransaction = movement.Kind is ImportKind.Income or ImportKind.Expense;
        var categoryId = isTransaction ? sync.CategoryOf(movement.CategoryId, movement.Kind == ImportKind.Income) : null;
        if (isTransaction && categoryId is null)
        {
            return (null, BluecoinsPendingReason.NeedsCategory);
        }

        return (new LedgerImportItem(
            Enum.Parse<LedgerImportKind>(movement.Kind.ToString()), accountId, movement.Amount, day, movement.Description, movement.Note, categoryId, counterId,
            isTransfer ? movement.CounterAmount ?? movement.Amount : null, isTransaction ? ImportLabels.Clean(movement.Labels) : []), null);
    }

    private BluecoinsPendingReason? CurrencyIssue(BluecoinsMovement movement, LedgerImportItem item)
    {
        bool Differs(long? externalId, Guid? accountId) =>
            externalId is { } external && accountId is { } account && Currencies.GetValueOrDefault(external) != currencies.GetValueOrDefault(account);

        return Differs(movement.AccountId, item.AccountId) || Differs(movement.CounterAccountId, item.CounterAccountId) ? BluecoinsPendingReason.CurrencyMismatch : null;
    }

    /// <summary>The currency of each account of the copy.</summary>
    public required IReadOnlyDictionary<long, string> Currencies { get; init; }

    /// <summary>What the ledger is told, hashed: it changes with the movement and with the account or the category chosen for it.</summary>
    private static string FingerprintOf(LedgerImportItem item) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(
        '\u001f', item.Kind, item.AccountId, item.Amount.ToString("0.00", CultureInfo.InvariantCulture), item.OccurredOn.ToString("O", CultureInfo.InvariantCulture), item.Description,
        item.Note, item.CategoryId, item.CounterAccountId, item.CounterAmount?.ToString("0.00", CultureInfo.InvariantCulture),
        string.Join(',', item.Tags.Order(StringComparer.Ordinal))))));

    /// <summary>What makes two movements look like the same one: the accounts, the day and the money.</summary>
    private sealed record MatchKey(LedgerImportKind Kind, Guid AccountId, Guid? CounterAccountId, DateOnly OccurredOn, decimal Amount, decimal? CounterAmount)
    {
        public static MatchKey Of(LedgerUnsyncedMovement movement) =>
            new(movement.Kind, movement.AccountId, movement.CounterAccountId, movement.OccurredOn, movement.Amount, movement.CounterAmount);

        public static MatchKey Of(LedgerImportItem item) => new(
            item.Kind, item.AccountId, item.CounterAccountId, item.OccurredOn,
            item.Kind is LedgerImportKind.Expense or LedgerImportKind.Transfer ? -item.Amount : item.Amount, item.CounterAmount);
    }
}
