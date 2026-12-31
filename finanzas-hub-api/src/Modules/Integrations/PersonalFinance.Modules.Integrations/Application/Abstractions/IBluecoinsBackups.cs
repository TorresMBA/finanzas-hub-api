using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Integrations.Domain;

namespace PersonalFinance.Modules.Integrations.Application.Abstractions;

/// <summary>Reads a backup of the Bluecoins app, so the module never depends on the library that opens it (ADR-025).</summary>
public interface IBluecoinsBackups
{
    /// <summary>
    /// What a backup holds. The content is not trusted: it must be the format that was studied, of a sane size, and
    /// anything else is an error of <see cref="BluecoinsErrors"/>. It never writes in the file nor in the ledger.
    /// </summary>
    Result<BluecoinsBackup> Read(byte[] content);
}
