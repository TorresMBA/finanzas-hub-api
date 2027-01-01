using PersonalFinance.BuildingBlocks.Domain;

namespace PersonalFinance.Modules.Integrations.Application.Abstractions;

/// <summary>The copy of Bluecoins found in a folder.</summary>
/// <param name="Hash">What its content adds up to.</param>
public sealed record BluecoinsDriveFile(string Id, string Hash, DateTimeOffset ModifiedAt);

/// <summary>Reads the folders people share with this installation. It never writes: a copy is theirs, and restoring one replaces what is in their phone.</summary>
public interface IBluecoinsDrive
{
    public static readonly Error NoAccess = Error.BusinessRule("bluecoins.folder_no_access", "The folder is not shared with the reader of this installation.");

    public static readonly Error Unavailable = Error.BusinessRule("bluecoins.drive_unavailable", "Google Drive did not answer. Try again in a few minutes.");

    /// <summary>Who a folder has to be shared with. Null when this installation does not offer it.</summary>
    string? ReaderEmail { get; }

    /// <summary>Whether the folder has another one directly inside with that name.</summary>
    Task<Result<bool>> HasFolderAsync(string folderId, string name, CancellationToken cancellationToken);

    /// <summary>The file Bluecoins synchronises, which is not the one with a date in its name. Null when there is none.</summary>
    Task<Result<BluecoinsDriveFile?>> FindCopyAsync(string folderId, CancellationToken cancellationToken);

    Task<Result<byte[]>> DownloadAsync(BluecoinsDriveFile file, CancellationToken cancellationToken);
}
