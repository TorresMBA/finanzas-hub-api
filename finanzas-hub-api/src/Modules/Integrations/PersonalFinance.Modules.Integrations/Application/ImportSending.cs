using Microsoft.EntityFrameworkCore;
using PersonalFinance.BuildingBlocks.Application.Abstractions;
using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Integrations.Application.Abstractions;
using PersonalFinance.Modules.Integrations.Domain;
using PersonalFinance.Modules.Ledger.Contracts;

namespace PersonalFinance.Modules.Integrations.Application;

/// <summary>What would become of the movements of a template if they also went to Bluecoins.</summary>
/// <param name="Sent">How many go in the next copies.</param>
/// <param name="Later">How many have a day to come, and go when it arrives.</param>
/// <param name="Kept">Those that only stay here, by reason.</param>
public sealed record ImportSendingResponse(int Sent, int Later, IReadOnlyList<ImportKeptResponse> Kept);

/// <param name="Lines">The first lines of the file it happens to.</param>
public sealed record ImportKeptResponse(BluecoinsOutgoingState Reason, int Count, IReadOnlyList<int> Lines);

/// <summary>
/// Sending to Bluecoins what comes in the template, when the person asks for it. A statement of a bank or an export
/// of Bluecoins never goes: the phone may have those movements already.
/// </summary>
internal sealed class ImportSending(IIntegrationsDb db, BluecoinsOutgoing outgoing, IClock clock)
{
    private const int MaxLines = 10;

    private static readonly Error TemplateOnly = Error.BusinessRule("imports.sending_template_only", "Only what comes in the template can also go to Bluecoins.");

    private static readonly Error Off = Error.BusinessRule("imports.sending_off", "Turn on sending to Bluecoins first.");

    /// <returns>Null when it is not something to offer: another format, already confirmed, or sending is off.</returns>
    public async Task<ImportSendingResponse?> PreviewAsync(
        ImportSession session, IReadOnlyList<ImportRecord> ready, IReadOnlyDictionary<Guid, string> currencies, CancellationToken cancellationToken)
    {
        if (session is not { Format: ImportFormat.Template, Status: ImportStatus.Review } || await ConnectionAsync(cancellationToken) is null
            || await db.BluecoinsSyncs.SingleOrDefaultAsync(cancellationToken) is not { } sync)
        {
            return null;
        }

        var movements = ready.Select(record =>
        {
            var item = ItemOf(session, record, CategoryOf(session, record)?.CategoryId);
            var movement = new LedgerOutgoingMovement(Guid.Empty, clock.UtcNow, item, true);
            return (record.Line, State: BluecoinsOutgoing.StateOf(movement, sync, currencies.GetValueOrDefault(item.AccountId)), HasHappened: outgoing.HasHappened(movement));
        }).ToList();
        var going = movements.Where(movement => movement.State == BluecoinsOutgoingState.Waiting).ToList();
        return new ImportSendingResponse(
            going.Count(movement => movement.HasHappened), going.Count(movement => !movement.HasHappened),
            movements.Where(movement => movement.State != BluecoinsOutgoingState.Waiting).GroupBy(movement => movement.State).OrderBy(group => group.Key)
                .Select(group => new ImportKeptResponse(group.Key, group.Count(), group.Select(movement => movement.Line).Take(MaxLines).ToList())).ToList());
    }

    /// <summary>Checks that an import can go and leaves the folder to be looked at soon, instead of when it was due.</summary>
    public async Task<Result> AskAsync(ImportSession session, CancellationToken cancellationToken)
    {
        if (session.Format != ImportFormat.Template)
        {
            return TemplateOnly;
        }

        if (await ConnectionAsync(cancellationToken) is not { } connection)
        {
            return Off;
        }

        connection.Hurry(clock.UtcNow);
        return Result.Success();
    }

    /// <summary>A line as a movement of the ledger. Its accounts have to be known.</summary>
    public static LedgerImportItem ItemOf(ImportSession session, ImportRecord record, Guid? mappedCategoryId) => new(
        Enum.Parse<LedgerImportKind>(record.Kind.ToString()), session.AccountOf(record.SourceAccount)!.AccountId!.Value, record.Amount, record.OccurredOn!.Value,
        record.Description, record.Note, record.CategoryId ?? mappedCategoryId,
        record.Kind == ImportKind.Transfer ? session.AccountOf(record.SourceCounterAccount)!.AccountId : null, record.CounterAmount,
        record.Labels.Split(',', StringSplitOptions.RemoveEmptyEntries));

    /// <summary>What the category the file gives a line is here; null when the line chose its own, or takes none.</summary>
    public static ImportCategory? CategoryOf(ImportSession session, ImportRecord record) =>
        record is { CategoryId: null, Kind: ImportKind.Income or ImportKind.Expense }
            ? session.CategoryOf(record.Kind == ImportKind.Income, record.SourceCategoryGroup, record.SourceCategory)
            : null;

    private Task<BluecoinsConnection?> ConnectionAsync(CancellationToken cancellationToken) =>
        db.BluecoinsConnections.SingleOrDefaultAsync(connection => connection.IsEnabled && connection.WritesSince != null, cancellationToken);
}
