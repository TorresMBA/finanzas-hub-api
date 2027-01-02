using Microsoft.EntityFrameworkCore;
using PersonalFinance.BuildingBlocks.Application.Security;
using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Categories.Contracts;
using PersonalFinance.Modules.Integrations.Application.Abstractions;
using PersonalFinance.Modules.Integrations.Domain;
using PersonalFinance.Modules.Ledger.Contracts;

namespace PersonalFinance.Modules.Integrations.Application;

/// <summary>How many movements a copy may void or stop bringing without a person saying so. From the configuration.</summary>
public sealed record BluecoinsLimits(int MaxRemovals = 20, int MaxRemovalPercent = 5);

/// <param name="Voided">Deleted in Bluecoins since the last copy.</param>
/// <param name="Matched">New ones that look like something registered here some other way.</param>
/// <param name="Missing">Those the copy does not bring, also since before.</param>
/// <param name="Removals">What is voided plus what goes missing with this copy.</param>
/// <param name="NeedsConfirmation">Whether that is more than what is accepted without asking.</param>
/// <param name="Reminders">Future dates of a reminder, which are left out.</param>
public sealed record BluecoinsCountsResponse(
    int New, int Edited, int Voided, int Restored, int Matched, int Pending, int Missing, int Unchanged, int Removals, bool NeedsConfirmation, int Reminders);

/// <param name="ExternalId">The id Bluecoins gives it, as text: JavaScript rounds the largest numbers.</param>
/// <param name="AccountId">The account of the person it is.</param>
/// <param name="SuggestedAccountId">One with the same name and currency, while none was chosen.</param>
public sealed record BluecoinsAccountResponse(
    string ExternalId, string Name, string Type, string Currency, bool IsCreditCard, bool IsHidden, Guid? AccountId, Guid? SuggestedAccountId, int MovementCount);

public sealed record BluecoinsCategoryResponse(
    string ExternalId, bool IsIncome, string Group, string Name, Guid? CategoryId, Guid? SuggestedCategoryId, int MovementCount);

/// <param name="Issue">What is wrong with it in Bluecoins, when it is unreadable.</param>
/// <param name="Amount">What it does to the account, in its currency. Null for one the copy does not bring.</param>
/// <param name="OperationId">The transaction it is here, or the one that looks like it.</param>
public sealed record BluecoinsChangeResponse(
    string ExternalId, BluecoinsChangeKind Change, BluecoinsPendingReason? Reason, BluecoinsIssue? Issue, ImportKind Kind, DateOnly? OccurredOn, string? Description, string? Account, decimal? Amount,
    Guid? OperationId);

/// <summary>An account in both places: <c>Bluecoins - FinanzasHub = NotSynced - OnlyHere</c>.</summary>
/// <param name="FinanzasHub">Null while the account is not chosen.</param>
/// <param name="NotSynced">What the movements of the copy still have to change here: new, edited, deleted, pending and missing ones.</param>
/// <param name="OnlyHere">What was registered here and is not in Bluecoins.</param>
/// <param name="Unexplained">What a movement that is up to date adds to a different amount. Always zero unless something is wrong.</param>
public sealed record BluecoinsBalanceResponse(
    string ExternalId, string Name, string Currency, decimal Bluecoins, decimal? FinanzasHub, decimal NotSynced, decimal OnlyHere, decimal Unexplained);

/// <param name="Changes">What is not up to date, up to <see cref="BluecoinsReader.MaxListed"/> of each kind.</param>
/// <param name="Balances">As they are now, before synchronising.</param>
public sealed record BluecoinsPreviewResponse(
    BluecoinsCountsResponse Counts, IReadOnlyList<BluecoinsAccountResponse> Accounts, IReadOnlyList<BluecoinsCategoryResponse> Categories,
    IReadOnlyList<BluecoinsChangeResponse> Changes, IReadOnlyList<BluecoinsBalanceResponse> Balances);

internal static class BluecoinsSyncErrors
{
    public static readonly Error NotConfigured =
        Error.BusinessRule("bluecoins.not_configured", "Choose first which of your accounts each account of Bluecoins is.");

    public const string TooManyRemovalsCode = "bluecoins.too_many_removals";

    public static Error TooManyRemovals(int removals) => Error.BusinessRule(
        TooManyRemovalsCode, $"This copy would take away {removals} movements. Nothing was changed: look at them and confirm that number.");
}

/// <summary>Reads what a plan needs and tells it. Everything is already limited to the current person and their book.</summary>
internal sealed class BluecoinsReader(
    IIntegrationsDb db, ImportReader imports, ILedgerSync ledger, ICategoryDirectory categories, IBluecoinsBackups backups, BluecoinsLimits limits)
{
    public const int MaxListed = 200;

    public (Guid WorkspaceId, Guid UserId)? Owner => imports.Owner;

    public Task<BluecoinsSync?> FindAsync(CancellationToken cancellationToken) => db.BluecoinsSyncs.SingleOrDefaultAsync(cancellationToken);

    /// <summary>The accounts money can be registered in. One of a goal or an investment is moved only by it.</summary>
    public async Task<IReadOnlyList<LedgerAccountBalance>> AccountsAsync(CancellationToken cancellationToken) =>
        (await imports.AccountsAsync(cancellationToken)).Where(account => account.Type != LedgerAccountType.Investment).ToList();

    /// <summary>What a copy would change. Before choosing anything every movement waits, which is what there is to see.</summary>
    public async Task<Result<BluecoinsPreviewResponse>> PreviewAsync(byte[] copy, CancellationToken cancellationToken)
    {
        if (Owner is not (var workspaceId, var userId))
        {
            return ImportErrors.Unauthenticated;
        }

        var backup = backups.Read(copy);
        if (backup.IsFailure)
        {
            return backup.Error;
        }

        var sync = await FindAsync(cancellationToken) ?? BluecoinsSync.Start(workspaceId, userId);
        var links = await db.BluecoinsLinks.AsNoTracking().ToListAsync(cancellationToken);
        return await DescribeAsync(backup.Value, sync, await PlanAsync(backup.Value, sync, links, cancellationToken), cancellationToken);
    }

    public async Task<List<BluecoinsChange>> PlanAsync(BluecoinsBackup backup, BluecoinsSync sync, IReadOnlyList<BluecoinsLink> links, CancellationToken cancellationToken) =>
        (await PlannerAsync(backup, sync, links, cancellationToken)).Plan(backup);

    public async Task<BluecoinsPlanner> PlannerAsync(BluecoinsBackup backup, BluecoinsSync sync, IReadOnlyList<BluecoinsLink> links, CancellationToken cancellationToken)
    {
        var accounts = await AccountsAsync(cancellationToken);
        return new BluecoinsPlanner(sync, links, accounts.ToDictionary(account => account.Id, account => account.Currency), await ledger.GetUnsyncedAsync(cancellationToken))
        {
            Currencies = backup.Accounts.ToDictionary(account => account.Id, account => account.Currency)
        };
    }

    public BluecoinsCountsResponse Count(IReadOnlyList<BluecoinsChange> changes, int reminders)
    {
        int Of(BluecoinsChangeKind kind) => changes.Count(change => change.Kind == kind);

        // Those already marked as missing were asked about when they went.
        var removals = Of(BluecoinsChangeKind.Voided) + changes.Count(change => change is { Kind: BluecoinsChangeKind.Missing, Link.MissingSince: null });
        var inForce = changes.Count(change => change.Link is { IsVoided: false });
        return new BluecoinsCountsResponse(
            Of(BluecoinsChangeKind.New), Of(BluecoinsChangeKind.Edited), Of(BluecoinsChangeKind.Voided), Of(BluecoinsChangeKind.Restored), Of(BluecoinsChangeKind.Matched),
            Of(BluecoinsChangeKind.Pending), Of(BluecoinsChangeKind.Missing), Of(BluecoinsChangeKind.Unchanged), removals,
            removals > limits.MaxRemovals || removals * 100 > inForce * limits.MaxRemovalPercent, reminders);
    }

    public static List<BluecoinsChangeResponse> List(BluecoinsBackup backup, IEnumerable<BluecoinsChange> changes)
    {
        var names = backup.Accounts.ToDictionary(account => account.Id, account => account.Name);
        return changes.Where(change => change.Kind is not (BluecoinsChangeKind.Unchanged or BluecoinsChangeKind.ToSend)).GroupBy(change => change.Kind).OrderBy(group => group.Key)
            .SelectMany(group => group.OrderByDescending(change => change.Movement?.OccurredOn).Take(MaxListed))
            .Select(change => new BluecoinsChangeResponse(
                Text(change.Movement?.Id ?? change.Link!.ExternalId), change.Kind, change.Reason, change.Reason == BluecoinsPendingReason.Unreadable ? change.Movement?.Issue : null, change.Movement?.Kind ?? change.Link!.Kind, change.Movement?.OccurredOn,
                change.Movement?.Description, change.Movement is { } movement ? names.GetValueOrDefault(movement.AccountId) : null, change.Movement?.SignedAmount,
                change.Link?.OperationId ?? change.MatchId))
            .ToList();
    }

    private async Task<BluecoinsPreviewResponse> DescribeAsync(
        BluecoinsBackup backup, BluecoinsSync sync, IReadOnlyList<BluecoinsChange> changes, CancellationToken cancellationToken)
    {
        var accounts = await AccountsAsync(cancellationToken);
        var known = await categories.ListAsync(cancellationToken);
        var inForce = backup.Movements.Where(movement => !movement.IsDeleted).ToList();
        var names = backup.Categories.ToDictionary(category => category.Id);
        return new BluecoinsPreviewResponse(
            Count(changes, backup.Reminders),
            backup.Accounts.Select(account => Describe(account, sync, accounts, inForce))
                .OrderByDescending(account => account.MovementCount).ThenBy(account => account.Name, StringComparer.InvariantCultureIgnoreCase).ToList(),
            inForce.Where(movement => movement.Kind is ImportKind.Income or ImportKind.Expense && movement.CategoryId is { } id && names.ContainsKey(id))
                .GroupBy(movement => (Id: movement.CategoryId!.Value, IsIncome: movement.Kind == ImportKind.Income))
                .Select(group => Describe(names[group.Key.Id], group.Key.IsIncome, group.Count(), sync, known))
                .OrderByDescending(category => category.MovementCount).ThenBy(category => category.Name, StringComparer.InvariantCultureIgnoreCase).ToList(),
            List(backup, changes),
            Compare(backup, sync, changes, accounts, await ledger.GetSyncedAsync(cancellationToken)));
    }

    private static BluecoinsAccountResponse Describe(
        BluecoinsAccount account, BluecoinsSync sync, IReadOnlyList<LedgerAccountBalance> accounts, IReadOnlyList<BluecoinsMovement> movements)
    {
        var chosen = sync.AccountOf(account.Id);
        var suggested = chosen is null
            ? accounts.FirstOrDefault(own => own.Currency == account.Currency && TextKey.Of(own.Name) == TextKey.Of(account.Name) && sync.Accounts.All(map => map.AccountId != own.Id))
            : null;
        return new BluecoinsAccountResponse(
            Text(account.Id), account.Name, account.TypeName, account.Currency, account.IsCreditCard, account.IsHidden, chosen, suggested?.Id,
            movements.Count(movement => movement.AccountId == account.Id || movement.CounterAccountId == account.Id));
    }

    private static BluecoinsCategoryResponse Describe(BluecoinsCategory category, bool isIncome, int count, BluecoinsSync sync, IReadOnlyList<CategoryInfo> known)
    {
        var chosen = sync.CategoryOf(category.Id, isIncome);
        return new BluecoinsCategoryResponse(
            Text(category.Id), isIncome, category.Group, category.Name, chosen,
            chosen is null ? UploadImportHandler.Match(known, isIncome, TextKey.Of(category.Group), TextKey.Of(category.Name)) : null, count);
    }

    private static List<BluecoinsBalanceResponse> Compare(
        BluecoinsBackup backup, BluecoinsSync sync, IReadOnlyList<BluecoinsChange> changes, IReadOnlyList<LedgerAccountBalance> accounts, IReadOnlyList<LedgerSyncedEntry> synced)
    {
        var theirs = backup.Movements.Where(movement => !movement.IsDeleted).SelectMany(EffectsOf).ToLookup(effect => effect.AccountId, effect => effect.Amount);

        // What is on its way there is still only here.
        var onTheWay = changes.Where(change => change.Kind == BluecoinsChangeKind.ToSend).Select(change => change.Link!.OperationId).ToHashSet();
        var ours = synced.Where(entry => !onTheWay.Contains(entry.OperationId)).ToLookup(entry => entry.AccountId, entry => entry.SignedAmount);
        var current = accounts.ToDictionary(account => account.Id, account => account.Balance);

        // Of what is said to be up to date, whatever the two places do not agree on.
        var upToDate = changes.Where(change => change is { Kind: BluecoinsChangeKind.Unchanged, Link.IsVoided: false }).ToList();
        var expected = upToDate.SelectMany(change => EffectsOf(change.Movement!)).ToLookup(effect => effect.AccountId, effect => effect.Amount);
        var operations = upToDate.Select(change => change.Link!.OperationId).ToHashSet();
        var actual = synced.Where(entry => operations.Contains(entry.OperationId)).ToLookup(entry => entry.AccountId, entry => entry.SignedAmount);
        return backup.Accounts.Select(account =>
        {
            var total = theirs[account.Id].Sum();
            if (sync.AccountOf(account.Id) is not { } id || !current.TryGetValue(id, out var balance))
            {
                return new BluecoinsBalanceResponse(Text(account.Id), account.Name, account.Currency, total, null, total, 0, 0);
            }

            var brought = ours[id].Sum();
            return new BluecoinsBalanceResponse(
                Text(account.Id), account.Name, account.Currency, total, balance, total - brought, balance - brought, expected[account.Id].Sum() - actual[id].Sum());
        }).OrderByDescending(account => account.NotSynced != account.OnlyHere).ThenBy(account => account.Name, StringComparer.InvariantCultureIgnoreCase).ToList();
    }

    private static IEnumerable<(long AccountId, decimal Amount)> EffectsOf(BluecoinsMovement movement)
    {
        yield return (movement.AccountId, movement.SignedAmount);
        if (movement.CounterAccountId is { } counter)
        {
            yield return (counter, movement.CounterAmount ?? movement.Amount);
        }
    }

    private static string Text(long id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
