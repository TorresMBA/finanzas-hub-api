using Microsoft.EntityFrameworkCore;
using PersonalFinance.BuildingBlocks.Application.Abstractions;
using PersonalFinance.BuildingBlocks.Application.Security;
using PersonalFinance.Modules.Integrations.Application.Abstractions;
using PersonalFinance.Modules.Integrations.Domain;
using PersonalFinance.Modules.Ledger.Contracts;

namespace PersonalFinance.Modules.Integrations.Application;

/// <summary>Where a movement registered here is on its way to Bluecoins.</summary>
public enum BluecoinsOutgoingState
{
    /// <summary>It goes with the next copy.</summary>
    Waiting,

    /// <summary>It is in the copy of the cloud; the phone has not shown yet that it has it.</summary>
    Sent,

    /// <summary>Its account is none of Bluecoins.</summary>
    NeedsAccount,

    /// <summary>Its category is none of Bluecoins.</summary>
    NeedsCategory,

    /// <summary>Its account is not in the base currency of Bluecoins.</summary>
    OtherCurrency,

    /// <summary>A goal, an investment, a shared expense or the fee of a transfer depends on it.</summary>
    UsedElsewhere
}

/// <summary>What was registered here and has to reach Bluecoins, and what became of what was sent.</summary>
internal sealed class BluecoinsOutgoing(IIntegrationsDb db, ILedgerSync ledger, IBook book, IClock clock)
{
    /// <summary>What was registered by hand, or brought in the template to be sent, since writing was turned on, together with what was already taken and waits to be sent again.</summary>
    public async Task<IReadOnlyList<LedgerOutgoingMovement>> RegisteredAsync(
        DateTimeOffset since, IReadOnlyCollection<BluecoinsLink> awaiting, CancellationToken cancellationToken)
    {
        var taken = awaiting.Select(link => link.OperationId).ToList();
        var movements = await ledger.GetOutgoingAsync(since, taken, cancellationToken);

        // What came from a file may have come from Bluecoins. Of those, only the ones the person asked to send go there.
        var ids = movements.Select(movement => (Guid?)movement.OperationId).ToList();
        var imported = await db.ImportRecords.AsNoTracking().Where(record => ids.Contains(record.OperationId)
                && !db.ImportSessions.Any(session => session.Id == record.SessionId && session.SendsToBluecoins))
            .Select(record => record.OperationId!.Value).ToListAsync(cancellationToken);
        return movements.Where(movement => !imported.Contains(movement.OperationId)).ToList();
    }

    /// <summary>Whether one not taken yet can go, and if not, why.</summary>
    /// <param name="currency">That of its account.</param>
    public static BluecoinsOutgoingState StateOf(LedgerOutgoingMovement movement, BluecoinsSync sync, string? currency)
    {
        var item = movement.Item;
        if (!movement.CanBeAdopted)
        {
            return BluecoinsOutgoingState.UsedElsewhere;
        }

        if (ExternalOf(sync, item.AccountId) is null || (item.Kind == LedgerImportKind.Transfer && (item.CounterAccountId is not { } counter || ExternalOf(sync, counter) is null)))
        {
            return BluecoinsOutgoingState.NeedsAccount;
        }

        if (item.Kind != LedgerImportKind.Transfer && !sync.Categories.Any(map => map.CategoryId == item.CategoryId && map.IsIncome == (item.Kind == LedgerImportKind.Income)))
        {
            return BluecoinsOutgoingState.NeedsCategory;
        }

        var isForeign = (currency is not null && sync.BaseCurrency is not null && currency != sync.BaseCurrency) || (item.CounterAmount ?? item.Amount) != item.Amount;
        return isForeign ? BluecoinsOutgoingState.OtherCurrency : BluecoinsOutgoingState.Waiting;
    }

    public static long? ExternalOf(BluecoinsSync sync, Guid? accountId) => sync.Accounts.FirstOrDefault(map => map.AccountId == accountId)?.ExternalId;

    /// <summary>The moment it is given there, where there is also an hour: that of registering it, if it was the same day.</summary>
    public DateTime MomentOf(LedgerOutgoingMovement movement)
    {
        var registered = Local(movement.RegisteredAt);
        return DateOnly.FromDateTime(registered) == movement.Item.OccurredOn ? registered : movement.Item.OccurredOn.ToDateTime(new TimeOnly(12, 0));
    }

    /// <summary>One of a day to come is not written yet: there, the future is made of reminders.</summary>
    public bool HasHappened(LedgerOutgoingMovement movement) => movement.Item.OccurredOn <= DateOnly.FromDateTime(Local(clock.UtcNow));

    /// <summary>After bringing a copy: what the phone has is done, and what it wrote over has to be sent again.</summary>
    /// <param name="hash">What Google says the copy adds up to. Null for one that does not come from there.</param>
    public async Task LookAsync(IReadOnlyList<BluecoinsChange> changes, BluecoinsBackup backup, string? hash, CancellationToken cancellationToken)
    {
        var awaiting = changes.Where(change => change.Link is { IsAwaiting: true }).ToList();
        if (awaiting.Count == 0)
        {
            return;
        }

        var connection = await db.BluecoinsConnections.SingleOrDefaultAsync(cancellationToken);
        if (connection?.Wrote(backup.LastChange) == true || connection?.HasTaken(hash) == true)
        {
            // It is the copy written from here, or the one of the last look: it says nothing new of the phone.
            return;
        }

        foreach (var change in awaiting)
        {
            if (change.Kind == BluecoinsChangeKind.ToSend)
            {
                change.Link!.Overwritten();
            }
            else
            {
                change.Link!.Arrived();
            }
        }

        if (connection?.WritesSince is null)
        {
            await ReleaseAsync(awaiting.Select(change => change.Link!).Where(link => link is { IsAwaiting: true, SentAt: null }).ToList(), cancellationToken);
        }
    }

    /// <summary>When nothing more is going to be sent, what never got there is of the person again.</summary>
    public async Task ReleaseUnsentAsync(CancellationToken cancellationToken) =>
        await ReleaseAsync(await db.BluecoinsLinks.Where(link => link.IsAwaiting && link.SentAt == null).ToListAsync(cancellationToken), cancellationToken);

    private async Task ReleaseAsync(List<BluecoinsLink> links, CancellationToken cancellationToken)
    {
        if (links.Count > 0)
        {
            await ledger.ApplyAsync(new LedgerSyncBatch([], [], [], [], string.Empty, Releases: links.ConvertAll(link => link.OperationId)), cancellationToken);
            db.BluecoinsLinks.RemoveRange(links);
        }
    }

    private DateTime Local(DateTimeOffset moment)
    {
        var zone = book.TimeZone is { } id && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var found) ? found : TimeZoneInfo.Utc;
        return TimeZoneInfo.ConvertTime(moment, zone).DateTime;
    }
}
