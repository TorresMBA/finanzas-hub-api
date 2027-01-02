using PersonalFinance.BuildingBlocks.Domain;

namespace PersonalFinance.Modules.Integrations.Application.Abstractions;

/// <summary>The copy of Bluecoins found in a folder.</summary>
/// <param name="Hash">What its content adds up to.</param>
public sealed record BluecoinsDriveFile(string Id, string Hash, DateTimeOffset ModifiedAt);

/// <summary>The two files the app synchronises with, to write over them.</summary>
/// <param name="CanWrite">Whether the folder is shared to edit, and not only to read.</param>
public sealed record BluecoinsDriveTarget(BluecoinsDriveFile Copy, BluecoinsDriveFile Tracker, bool CanWrite);

/// <summary>
/// Reads the folders people share with this installation. It writes only over the copy of who turned that on, because
/// what is there replaces what is in their phone.
/// </summary>
public interface IBluecoinsDrive
{
    public static readonly Error NoAccess = Error.BusinessRule("bluecoins.folder_no_access", "The folder is not shared with the reader of this installation.");

    public static readonly Error Unavailable = Error.BusinessRule("bluecoins.drive_unavailable", "Google Drive did not answer. Try again in a few minutes.");

    public static readonly Error ReadOnly = Error.BusinessRule("bluecoins.folder_read_only", "The folder is shared only to read. Share it to edit.");

    public static readonly Error Changed = Error.Conflict("bluecoins.copy_changed", "The copy changed meanwhile. Nothing of the phone was lost.");

    /// <summary>Who a folder has to be shared with. Null when this installation does not offer it.</summary>
    string? ReaderEmail { get; }

    /// <summary>Whether the folder has another one directly inside with that name.</summary>
    Task<Result<bool>> HasFolderAsync(string folderId, string name, CancellationToken cancellationToken);

    /// <summary>The file Bluecoins synchronises, which is not the one with a date in its name. Null when there is none.</summary>
    Task<Result<BluecoinsDriveFile?>> FindCopyAsync(string folderId, CancellationToken cancellationToken);

    /// <summary>The copy and its tracker. Null when either is missing.</summary>
    Task<Result<BluecoinsDriveTarget?>> FindTargetAsync(string folderId, CancellationToken cancellationToken);

    /// <summary>Leaves a new copy in the place of that one, only if neither file changed since they were found.</summary>
    /// <returns>The copy as it was left.</returns>
    Task<Result<BluecoinsDriveFile>> ReplaceAsync(BluecoinsDriveTarget target, string folderId, byte[] content, byte[] tracker, CancellationToken cancellationToken);

    Task<Result<byte[]>> DownloadAsync(BluecoinsDriveFile file, CancellationToken cancellationToken);
}
