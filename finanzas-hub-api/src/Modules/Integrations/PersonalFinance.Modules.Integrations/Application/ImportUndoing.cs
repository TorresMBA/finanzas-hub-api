using Microsoft.EntityFrameworkCore;
using PersonalFinance.BuildingBlocks.Application.Abstractions;
using PersonalFinance.BuildingBlocks.Application.Messaging;
using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Integrations.Application.Abstractions;
using PersonalFinance.Modules.Integrations.Domain;
using PersonalFinance.Modules.Ledger.Contracts;

namespace PersonalFinance.Modules.Integrations.Application;

/// <summary>Why a confirmed import cannot be undone.</summary>
public enum ImportUndoBlock
{
    /// <summary>Some of its movements are in Bluecoins, or about to be, and are corrected there.</summary>
    InBluecoins,

    /// <summary>A goal or a shared expense depends on some of its movements.</summary>
    UsedElsewhere
}

/// <param name="Movements">How many are still in force and would be voided.</param>
/// <param name="Block">Null when it can be undone.</param>
public sealed record ImportUndoResponse(int Movements, ImportUndoBlock? Block);

internal sealed class ImportUndoing(IIntegrationsDb db, ILedgerImport ledger)
{
    public async Task<ImportUndoResponse?> PreviewAsync(ImportSession session, IReadOnlyList<ImportRecord> records, CancellationToken cancellationToken)
    {
        if (session.Status != ImportStatus.Committed)
        {
            return null;
        }

        var operations = OperationsOf(records);
        var standing = await ledger.GetStandingAsync(operations, cancellationToken);
        if (standing.InForce == 0)
        {
            return null;
        }

        if (await IsInBluecoinsAsync(operations, cancellationToken))
        {
            return new ImportUndoResponse(standing.InForce, ImportUndoBlock.InBluecoins);
        }

        return new ImportUndoResponse(standing.InForce, standing.InUse > 0 ? ImportUndoBlock.UsedElsewhere : null);
    }

    public static List<Guid> OperationsOf(IReadOnlyList<ImportRecord> records) => records.Select(record => record.OperationId).OfType<Guid>().ToList();

    /// <summary>Also the ones already given an id there that have not left yet.</summary>
    public Task<bool> IsInBluecoinsAsync(IReadOnlyCollection<Guid> operations, CancellationToken cancellationToken) =>
        db.BluecoinsLinks.AnyAsync(link => operations.Contains(link.OperationId), cancellationToken);
}

/// <summary>Voids at once every movement of a confirmed import. The accounts and categories it created stay.</summary>
public sealed record UndoImportCommand(Guid ImportId, string IdempotencyKey) : ICommand<ImportDetailResponse>, IIdempotentCommand;

internal sealed class UndoImportHandler(ImportReader reader, ImportUndoing undoing, ILedgerImport ledger, IAuditLog audit, IClock clock)
    : ICommandHandler<UndoImportCommand, ImportDetailResponse>
{
    private const string Reason = "Importación deshecha";

    private static readonly Error InBluecoins = Error.BusinessRule("imports.undo_in_bluecoins", "Some of its movements are already in Bluecoins. Correct them there.");

    public async Task<Result<ImportDetailResponse>> HandleAsync(UndoImportCommand command, CancellationToken cancellationToken)
    {
        if (await reader.FindAsync(command.ImportId, cancellationToken) is not { } session)
        {
            return ImportErrors.NotFound;
        }

        var undone = session.Undo(clock.UtcNow);
        if (undone.IsFailure)
        {
            return undone.Error;
        }

        var records = await reader.RecordsAsync(session.Id, cancellationToken);
        var operations = ImportUndoing.OperationsOf(records);
        if (await undoing.IsInBluecoinsAsync(operations, cancellationToken))
        {
            return InBluecoins;
        }

        var voided = await ledger.VoidAsync(operations, Reason, cancellationToken);
        if (voided.IsFailure)
        {
            return voided.Error;
        }

        audit.Record(new AuditEntry("integrations", "imports.undone", "import", session.Id)
        {
            OwnerUserId = session.OwnerUserId,
            After = new { session.FileName, Voided = voided.Value, session.ImportedCount }
        });
        return await reader.DescribeAsync(session, records, null, 0, cancellationToken);
    }
}
