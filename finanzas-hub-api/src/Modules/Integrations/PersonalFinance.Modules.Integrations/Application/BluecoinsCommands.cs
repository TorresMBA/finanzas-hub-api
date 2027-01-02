using Microsoft.EntityFrameworkCore;
using PersonalFinance.BuildingBlocks.Application.Abstractions;
using PersonalFinance.BuildingBlocks.Application.Messaging;
using PersonalFinance.BuildingBlocks.Application.Security;
using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Categories.Contracts;
using PersonalFinance.Modules.Integrations.Application.Abstractions;
using PersonalFinance.Modules.Integrations.Domain;
using PersonalFinance.Modules.Ledger.Contracts;

namespace PersonalFinance.Modules.Integrations.Application;

/// <summary>What a copy of Bluecoins would change. It writes nothing and the copy is not kept.</summary>
public sealed record PreviewBluecoinsQuery(byte[] Copy) : IQuery<BluecoinsPreviewResponse>;

internal sealed class PreviewBluecoinsHandler(BluecoinsReader reader) : IQueryHandler<PreviewBluecoinsQuery, BluecoinsPreviewResponse>
{
    public Task<Result<BluecoinsPreviewResponse>> HandleAsync(PreviewBluecoinsQuery query, CancellationToken cancellationToken) =>
        reader.PreviewAsync(query.Copy, cancellationToken);
}

/// <summary>An account to open empty. A credit card is opened from the accounts, where its terms are asked.</summary>
public sealed record BluecoinsNewAccount(string Name, NewAccountType Type, string Currency);

/// <param name="Group">The category it goes under, created too when missing. Empty for none.</param>
public sealed record BluecoinsNewCategory(string Name, string Group);

/// <param name="AccountId">One of the person's accounts; null, with nothing to create, takes the choice back.</param>
public sealed record BluecoinsAccountChoice(long ExternalId, Guid? AccountId, BluecoinsNewAccount? Create = null);

/// <param name="CategoryId">One of the person's categories; null, with nothing to create, takes the choice back.</param>
public sealed record BluecoinsCategoryChoice(long ExternalId, bool IsIncome, Guid? CategoryId, BluecoinsNewCategory? Create = null);

/// <summary>Says which account and which category of the person each one of Bluecoins is. The ones not named stay as they were.</summary>
public sealed record MapBluecoinsCommand(IReadOnlyList<BluecoinsAccountChoice> Accounts, IReadOnlyList<BluecoinsCategoryChoice> Categories) : ICommand<Unit>;

internal sealed class MapBluecoinsHandler(
    IIntegrationsDb db, BluecoinsReader reader, ICategoryLookup categories, ICategoryDirectory directory, ILedgerImport ledger, IAuditLog audit)
    : ICommandHandler<MapBluecoinsCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(MapBluecoinsCommand command, CancellationToken cancellationToken)
    {
        if (reader.Owner is not (var workspaceId, var userId))
        {
            return ImportErrors.Unauthenticated;
        }

        var accounts = (await reader.AccountsAsync(cancellationToken)).Select(account => account.Id).ToHashSet();
        if (command.Accounts.Any(choice => choice.AccountId is { } id && !accounts.Contains(id)))
        {
            return ImportErrors.AccountNotFound;
        }

        var invalid = await FindInvalidAsync(command.Categories, cancellationToken);
        if (invalid is not null)
        {
            return invalid;
        }

        if (await reader.FindAsync(cancellationToken) is not { } sync)
        {
            sync = BluecoinsSync.Start(workspaceId, userId);
            db.BluecoinsSyncs.Add(sync);
        }

        var failed = await MapAccountsAsync(sync, command.Accounts, cancellationToken) ?? await MapCategoriesAsync(sync, command.Categories, cancellationToken);
        if (failed is not null)
        {
            return failed;
        }

        audit.Record(new AuditEntry("integrations", "bluecoins.mapped", "bluecoins_sync", sync.Id)
        {
            OwnerUserId = userId,
            After = new { Accounts = command.Accounts.Count, Categories = command.Categories.Count }
        });
        return Unit.Value;
    }

    private async Task<Error?> MapAccountsAsync(BluecoinsSync sync, IReadOnlyList<BluecoinsAccountChoice> choices, CancellationToken cancellationToken)
    {
        // Taken back first, so that two accounts can swap places in one go.
        foreach (var choice in choices.Where(choice => sync.AccountOf(choice.ExternalId) != choice.AccountId))
        {
            sync.MapAccount(choice.ExternalId, null);
        }

        foreach (var choice in choices)
        {
            var accountId = choice.AccountId;
            if (choice is { AccountId: null, Create: { } account })
            {
                var opened = await ledger.OpenAccountAsync(account.Name, Enum.Parse<LedgerAccountType>(account.Type.ToString()), account.Currency, cancellationToken);
                if (opened.IsFailure)
                {
                    return opened.Error;
                }

                accountId = opened.Value;
            }

            var mapped = sync.MapAccount(choice.ExternalId, accountId);
            if (mapped.IsFailure)
            {
                return mapped.Error;
            }
        }

        return null;
    }

    private async Task<Error?> MapCategoriesAsync(BluecoinsSync sync, IReadOnlyList<BluecoinsCategoryChoice> choices, CancellationToken cancellationToken)
    {
        foreach (var choice in choices)
        {
            var categoryId = choice.CategoryId;
            if (choice is { CategoryId: null, Create: { } category })
            {
                var created = await directory.EnsureAsync(
                    choice.IsIncome ? CategoryUse.Income : CategoryUse.Expense, category.Name, category.Group.Length > 0 ? category.Group : null, cancellationToken);
                if (created.IsFailure)
                {
                    return created.Error;
                }

                categoryId = created.Value;
            }

            sync.MapCategory(choice.ExternalId, choice.IsIncome, categoryId);
        }

        return null;
    }

    private async Task<Error?> FindInvalidAsync(IReadOnlyList<BluecoinsCategoryChoice> choices, CancellationToken cancellationToken)
    {
        var known = await categories.GetAsync(choices.Select(choice => choice.CategoryId).OfType<Guid>().Distinct().ToList(), cancellationToken);
        foreach (var choice in choices.Where(choice => choice.CategoryId is not null))
        {
            if (!known.TryGetValue(choice.CategoryId!.Value, out var category) || category.IsArchived)
            {
                return ImportErrors.CategoryNotFound;
            }

            if (category.Use == CategoryUse.Income != choice.IsIncome)
            {
                return ImportErrors.CategoryKindMismatch;
            }
        }

        return null;
    }
}

/// <summary>Makes the books of the person say what a copy of Bluecoins says. The same copy again changes nothing.</summary>
/// <param name="CopiedAt">When the copy was made, to refuse one older than the last.</param>
/// <param name="ConfirmedRemovals">How many movements the person accepts to lose, when they are more than usual: the number they were shown.</param>
/// <param name="Hash">What Google says the copy adds up to, when it comes from there.</param>
public sealed record SyncBluecoinsCommand(
    byte[] Copy, DateTimeOffset CopiedAt, BluecoinsMatches Matches, int? ConfirmedRemovals, string IdempotencyKey, string? Hash = null)
    : ICommand<BluecoinsSyncResponse>, IIdempotentCommand;

/// <param name="Counts">What was done. What the ledger refused is counted as pending.</param>
/// <param name="Waiting">What was left for the person: pending, missing and, unless they said what to do, matched. Up to <see cref="BluecoinsReader.MaxListed"/> of each.</param>
/// <param name="WaitingCount">How many they are in all.</param>
public sealed record BluecoinsSyncResponse(DateTimeOffset CopiedAt, DateTimeOffset SyncedAt, BluecoinsCountsResponse Counts, IReadOnlyList<BluecoinsChangeResponse> Waiting,
    int WaitingCount);

internal sealed class SyncBluecoinsHandler(
    IIntegrationsDb db, BluecoinsReader reader, BluecoinsOutgoing outgoing, IBluecoinsBackups backups, ILedgerSync ledger, IRowLock rows, IAuditLog audit, IBook book, IClock clock)
    : ICommandHandler<SyncBluecoinsCommand, BluecoinsSyncResponse>
{
    private const string VoidReason = "Eliminado en Bluecoins";

    /// <summary>What is older than this is not news.</summary>
    private const int NewsDays = 7;

    public async Task<Result<BluecoinsSyncResponse>> HandleAsync(SyncBluecoinsCommand command, CancellationToken cancellationToken)
    {
        var backup = backups.Read(command.Copy);
        if (backup.IsFailure)
        {
            return backup.Error;
        }

        // Locked before reading: two at once would each register the same new movements.
        var syncId = await db.BluecoinsSyncs.AsNoTracking().Select(row => (Guid?)row.Id).SingleOrDefaultAsync(cancellationToken);
        if (syncId is { } id)
        {
            await rows.LockAsync<BluecoinsSync>(id, cancellationToken);
        }

        if (await reader.FindAsync(cancellationToken) is not { } sync)
        {
            return BluecoinsSyncErrors.NotConfigured;
        }

        // The first time everything is new, and nobody wants hundreds of notices of the past.
        DateOnly? newsFrom = sync.SyncedAt is null ? null : Today().AddDays(-NewsDays);
        var brought = sync.Bring(command.CopiedAt.ToUniversalTime(), backup.Value.BaseCurrency, clock.UtcNow);
        if (brought.IsFailure)
        {
            return brought.Error;
        }

        var links = await db.BluecoinsLinks.ToListAsync(cancellationToken);
        var changes = await reader.PlanAsync(backup.Value, sync, links, cancellationToken);
        var counts = reader.Count(changes, backup.Value.Reminders);
        if (counts.NeedsConfirmation && command.ConfirmedRemovals != counts.Removals)
        {
            return BluecoinsSyncErrors.TooManyRemovals(counts.Removals);
        }

        var done = await ApplyAsync(Decide(changes, command.Matches), sync, newsFrom, cancellationToken);
        await outgoing.LookAsync(done, backup.Value, command.Hash, cancellationToken);
        var result = reader.Count(done, backup.Value.Reminders) with { Removals = counts.Removals, NeedsConfirmation = counts.NeedsConfirmation };
        audit.Record(new AuditEntry("integrations", "bluecoins.synced", "bluecoins_sync", sync.Id) { OwnerUserId = sync.OwnerUserId, After = new { sync.CopiedAt, Counts = result } });
        var waiting = done
            .Where(change => change.Kind is BluecoinsChangeKind.Pending or BluecoinsChangeKind.Missing || (change.Kind == BluecoinsChangeKind.Matched && change.Link is null))
            .ToList();
        return new BluecoinsSyncResponse(sync.CopiedAt!.Value, sync.SyncedAt!.Value, result, BluecoinsReader.List(backup.Value, waiting), waiting.Count);
    }

    private DateOnly Today()
    {
        var zone = book.TimeZone is { } id && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var found) ? found : TimeZoneInfo.Utc;
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, zone).DateTime);
    }

    /// <summary>Says what becomes of each match. One that is held has nothing to write.</summary>
    private static List<BluecoinsChange> Decide(List<BluecoinsChange> changes, BluecoinsMatches matches) => changes.ConvertAll(change => (change.Kind, matches) switch
    {
        (BluecoinsChangeKind.Matched, BluecoinsMatches.Register) => change with { Kind = BluecoinsChangeKind.New, MatchId = null },
        (BluecoinsChangeKind.Matched, BluecoinsMatches.Hold) => change with { Item = null },
        _ => change
    });

    /// <returns>The changes as they ended up: with the link of each, or pending for what the ledger refused.</returns>
    private async Task<List<BluecoinsChange>> ApplyAsync(
        List<BluecoinsChange> changes, BluecoinsSync sync, DateOnly? newsFrom, CancellationToken cancellationToken)
    {
        BluecoinsLink LinkFor(BluecoinsChange change) => BluecoinsLink.Create(
            sync.WorkspaceId, sync.OwnerUserId, change.Movement!.Id, change.Movement.CounterId, change.Movement.Kind, change.Fingerprint);

        bool IsReplaced(BluecoinsChange change) =>
            change is { Kind: BluecoinsChangeKind.Edited or BluecoinsChangeKind.Restored, Link: { } link, Movement: { } movement } && !link.CanBecome(movement.Kind);

        // What became of another kind, like an expense that was a transfer, is a new operation; the one before is voided.
        var posts = changes.Index().Where(row => row.Item.Kind == BluecoinsChangeKind.New || IsReplaced(row.Item)).Select(row => (row.Index, Link: LinkFor(row.Item))).ToList();
        var writes = changes.Index().Where(row => row.Item.Kind is BluecoinsChangeKind.Edited or BluecoinsChangeKind.Restored && !IsReplaced(row.Item)).ToList();
        var adoptions = changes.Index().Where(row => row.Item is { Kind: BluecoinsChangeKind.Matched, Item: not null }).Select(row => (row.Index, Link: LinkFor(row.Item))).ToList();
        var outcome = await ledger.ApplyAsync(
            new LedgerSyncBatch(
                posts.Select(post => new LedgerSyncPost(post.Link.Id, changes[post.Index].Item!)).ToList(),
                writes.Select(write => new LedgerSyncWrite(write.Item.Link!.OperationId, write.Item.Item!)).ToList(),
                changes.Where(change => change.Kind == BluecoinsChangeKind.Voided).Select(change => change.Link!.OperationId).ToList(),
                adoptions.Select(adoption => new LedgerSyncAdoption(changes[adoption.Index].MatchId!.Value, adoption.Link.Id)).ToList(), VoidReason, newsFrom),
            cancellationToken);

        var done = changes.ToList();
        foreach (var (position, (index, link)) in posts.Index())
        {
            if (outcome.Posted[position] is not { } operationId)
            {
                done[index] = Refused(changes[index]);
                continue;
            }

            link.PointTo(operationId);
            db.BluecoinsLinks.Add(link);
            done[index] = changes[index] with { Link = link };
        }

        var replaced = posts.Where(post => done[post.Index].Kind != BluecoinsChangeKind.Pending && changes[post.Index].Link is not null).Select(post => changes[post.Index].Link!).ToList();
        if (replaced.Count > 0)
        {
            await ledger.ApplyAsync(new LedgerSyncBatch([], [], replaced.Select(link => link.OperationId).ToList(), [], "Cambió de tipo en Bluecoins"), cancellationToken);
            db.BluecoinsLinks.RemoveRange(replaced);
        }

        foreach (var (position, (index, change)) in writes.Index())
        {
            if (outcome.RefusedWrites.ContainsKey(position))
            {
                done[index] = Refused(change);
                continue;
            }

            change.Link!.Written(change.Movement!.Id, change.Movement.CounterId, change.Movement.Kind, change.Fingerprint);
        }

        foreach (var (index, link) in adoptions)
        {
            if (outcome.RefusedAdoptions.Contains(changes[index].MatchId!.Value))
            {
                done[index] = Refused(changes[index]);
                continue;
            }

            link.PointTo(changes[index].MatchId!.Value);
            db.BluecoinsLinks.Add(link);
            done[index] = changes[index] with { Link = link };
        }

        foreach (var change in done.Where(change => change.Link is not null))
        {
            Mark(change);
        }

        return done;
    }

    private static BluecoinsChange Refused(BluecoinsChange change) =>
        change with { Kind = BluecoinsChangeKind.Pending, Reason = BluecoinsPendingReason.Refused };

    private void Mark(BluecoinsChange change)
    {
        switch (change.Kind)
        {
            case BluecoinsChangeKind.Voided:
                change.Link!.Voided();
                break;
            case BluecoinsChangeKind.Missing:
                change.Link!.Missing(clock.UtcNow);
                break;
            case BluecoinsChangeKind.Unchanged or BluecoinsChangeKind.Pending:
                change.Link!.Found();
                break;
        }
    }
}
