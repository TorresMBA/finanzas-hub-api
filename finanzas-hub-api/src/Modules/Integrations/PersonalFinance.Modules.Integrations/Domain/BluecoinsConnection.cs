using System.Security.Cryptography;
using System.Text.RegularExpressions;
using PersonalFinance.BuildingBlocks.Domain;

namespace PersonalFinance.Modules.Integrations.Domain;

/// <summary>What to do with a new movement that looks like one registered here some other way.</summary>
public enum BluecoinsMatches
{
    /// <summary>Leave it waiting, which is what happens when nobody has said.</summary>
    Hold,

    /// <summary>They are the same: the one here becomes the one of Bluecoins, as it is.</summary>
    Link,

    /// <summary>They are different: register the one of Bluecoins too.</summary>
    Register
}

/// <summary>How the last look at the folder ended.</summary>
public enum BluecoinsCheck
{
    Synced,

    /// <summary>The copy is the one already brought.</summary>
    Unchanged,

    /// <summary>It would take away more movements than usual: the person has to say so.</summary>
    NeedsConfirmation,

    /// <summary>The folder is not shared any more, or is not there.</summary>
    NoAccess,

    /// <summary>The folder does not have the file Bluecoins keeps its copy in.</summary>
    NoCopy,

    /// <summary>It is not a copy, or is from a version of Bluecoins that has not been checked.</summary>
    InvalidCopy,

    /// <summary>Older than the last one that was brought.</summary>
    OlderCopy,

    /// <summary>Google did not answer. It is tried again on its own.</summary>
    Unavailable
}

/// <summary>How the last attempt to write in the folder ended.</summary>
public enum BluecoinsWrite
{
    Written,

    /// <summary>The copy changed just before, or while writing. It is tried again soon.</summary>
    Postponed,

    /// <summary>The folder is shared only to read.</summary>
    ReadOnly,

    /// <summary>The copy is not one that is known how to write. Nothing was touched.</summary>
    Refused,

    /// <summary>Google did not answer. It is tried again on its own.</summary>
    Unavailable
}

/// <summary>
/// The folder of Google Drive a person keeps their copy of Bluecoins in, whether it is looked at, and how that is
/// going. Anyone may type the address of a folder, and the reader of this installation may see folders of several
/// people: so a folder is read only after its owner shows they can write in it, by creating a folder with a code.
/// </summary>
public sealed partial class BluecoinsConnection : AggregateRoot, IOwned
{
    public static readonly Error FolderInvalid = Error.Validation(
        "bluecoins.folder_invalid", "That is not the address of a folder of Google Drive.",
        new Dictionary<string, string[]> { ["folder"] = ["That is not the address of a folder of Google Drive."] });

    public static readonly Error NotVerified = Error.BusinessRule("bluecoins.not_connected", "Connect the folder of Bluecoins first.");

    public static readonly Error Disabled = Error.BusinessRule("bluecoins.disabled", "The synchronisation is off.");

    /// <summary>Without letters or digits that are mistaken for one another.</summary>
    private const string CodeAlphabet = "abcdefghjkmnpqrstuvwxyz23456789";

    private static readonly TimeSpan RetryAfterOutage = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan RetryWriting = TimeSpan.FromMinutes(2);

    /// <summary>A little over what the files have to be left alone for, counting from our own writing.</summary>
    private static readonly TimeSpan NextBatch = TimeSpan.FromMinutes(3);

    private BluecoinsConnection()
    {
    }

    private BluecoinsConnection(Guid id) : base(id)
    {
    }

    public Guid WorkspaceId { get; private set; }

    public Guid OwnerUserId { get; private set; }

    public string FolderId { get; private set; } = null!;

    /// <summary>The name of the folder that shows who asks can write there.</summary>
    public string Code { get; private set; } = null!;

    public DateTimeOffset? VerifiedAt { get; private set; }

    public bool IsEnabled { get; private set; }

    /// <summary>When the person said for the first time, with this folder, to go ahead. Until then nothing is brought on its own.</summary>
    public DateTimeOffset? StartedAt { get; private set; }

    public DateTimeOffset? NextCheckAt { get; private set; }

    /// <summary>The person asked for it now, and with what answers. Null once it was done.</summary>
    public DateTimeOffset? RequestedAt { get; private set; }

    public BluecoinsMatches RequestedMatches { get; private set; }

    public int? RequestedRemovals { get; private set; }

    public BluecoinsCheck? LastCheck { get; private set; }

    public DateTimeOffset? CheckedAt { get; private set; }

    /// <summary>The copy of the last look: what Google says its content adds up to, and when it was made.</summary>
    public string? CopyHash { get; private set; }

    public DateTimeOffset? CopyAt { get; private set; }

    /// <summary>What the last synchronisation left for the person to look at.</summary>
    public int Waiting { get; private set; }

    /// <summary>Since when what is registered here is also written in Bluecoins. Null when it is not.</summary>
    public DateTimeOffset? WritesSince { get; private set; }

    /// <summary>The last change of the copy written here, which is how it is told from one the phone makes.</summary>
    public long? WrittenChange { get; private set; }

    public BluecoinsWrite? LastWrite { get; private set; }

    public DateTimeOffset? WrittenAt { get; private set; }

    public static BluecoinsConnection Start(Guid workspaceId, Guid ownerUserId) => new(NewId()) { WorkspaceId = workspaceId, OwnerUserId = ownerUserId };

    /// <summary>Takes the folder from its address or its id. Another folder starts again: it has to be shown to be theirs and confirmed.</summary>
    public Result Connect(string? folder)
    {
        var match = FolderPattern().Match(folder?.Trim() ?? string.Empty);
        if (!match.Success)
        {
            return FolderInvalid;
        }

        var folderId = match.Groups["id"].Value;
        IsEnabled = true;
        if (folderId == FolderId)
        {
            return Result.Success();
        }

        (FolderId, Code) = (folderId, $"finanzashub-{RandomNumberGenerator.GetString(CodeAlphabet, 8)}");
        (VerifiedAt, StartedAt, NextCheckAt, RequestedAt, LastCheck, CheckedAt, CopyHash, CopyAt, Waiting) = (null, null, null, null, null, null, null, null, 0);
        (WritesSince, WrittenChange, LastWrite, WrittenAt) = (null, null, null, null);
        return Result.Success();
    }

    public void Verify(DateTimeOffset now) => VerifiedAt ??= now;

    public void Turn(bool on, DateTimeOffset now)
    {
        IsEnabled = on;
        NextCheckAt = on && StartedAt is not null ? now : null;
        RequestedAt = null;
    }

    /// <summary>Also writes there what is registered here from now on, or stops. Only once it has brought what there was.</summary>
    public Result TurnWriting(bool on, DateTimeOffset now)
    {
        if (on && !IsEnabled)
        {
            return Disabled;
        }

        if (on && (VerifiedAt is null || StartedAt is null))
        {
            return NotVerified;
        }

        (WritesSince, LastWrite) = (on ? WritesSince ?? now : null, null);
        return Result.Success();
    }

    /// <summary>A copy written here, and not by the phone.</summary>
    public bool Wrote(long? lastChange) => lastChange is not null && lastChange == WrittenChange;

    /// <summary>
    /// Whether what that copy says was already taken. The change written last does not tell one written before it, when
    /// a later write did not get there. One that was not synchronised, like one that waits for a confirmation, was not taken.
    /// </summary>
    public bool HasTaken(string? hash) =>
        hash is not null && hash == CopyHash && LastCheck is not (BluecoinsCheck.NeedsConfirmation or BluecoinsCheck.InvalidCopy or BluecoinsCheck.OlderCopy);

    /// <summary>Said before writing, so that the copy is known even if what comes after fails.</summary>
    public void Writing(long lastChange) => WrittenChange = lastChange;

    /// <param name="copy">The copy that was left there, when it was written: it is not a new one to bring.</param>
    /// <param name="isFull">The copy took all it could, so there may be more waiting.</param>
    public void NoteWrite(BluecoinsWrite outcome, BluecoinsCopyInfo? copy, bool isFull, DateTimeOffset now)
    {
        LastWrite = outcome;
        if (copy is not null)
        {
            (CopyHash, WrittenAt) = (copy.Hash, now);
            if (isFull)
            {
                Hurry(now + NextBatch);
            }
        }
        else if (IsEnabled && outcome == BluecoinsWrite.Postponed)
        {
            NextCheckAt = now + RetryWriting;
        }
    }

    /// <summary>Leaves it asked for: the background process does it, because it may take longer than a request should.</summary>
    public Result Request(BluecoinsMatches matches, int? confirmedRemovals, DateTimeOffset now)
    {
        if (VerifiedAt is null)
        {
            return NotVerified;
        }

        if (!IsEnabled)
        {
            return Disabled;
        }

        StartedAt ??= now;
        (NextCheckAt, RequestedAt, RequestedMatches, RequestedRemovals) = (now, now, matches, confirmedRemovals);
        return Result.Success();
    }

    /// <summary>Brings the next look forward, without answering for the person anything it may ask.</summary>
    public void Hurry(DateTimeOffset moment)
    {
        if (IsEnabled && NextCheckAt > moment)
        {
            NextCheckAt = moment;
        }
    }

    public bool IsDue(DateTimeOffset now) => IsEnabled && VerifiedAt is not null && NextCheckAt <= now;

    /// <summary>Notes how a look ended.</summary>
    /// <param name="request">The request it answered, if any: one made meanwhile is still to be done.</param>
    public void Checked(BluecoinsCheck check, DateTimeOffset? request, BluecoinsCopyInfo? copy, int? waiting, DateTimeOffset now, TimeSpan interval)
    {
        (LastCheck, CheckedAt) = (check, now);
        if (copy is not null)
        {
            (CopyHash, CopyAt) = (copy.Hash, copy.ModifiedAt);
        }

        Waiting = waiting ?? Waiting;
        if (!IsEnabled || RequestedAt != request)
        {
            return;
        }

        if (check == BluecoinsCheck.Unavailable)
        {
            NextCheckAt = now + RetryAfterOutage;
            return;
        }

        (NextCheckAt, RequestedAt, RequestedMatches, RequestedRemovals) = (now + interval, null, BluecoinsMatches.Hold, null);
    }

    [GeneratedRegex(@"^(?:https://drive\.google\.com/drive/(?:u/\d+/)?(?:mobile/)?folders/)?(?<id>[A-Za-z0-9_-]{10,100})(?:[/?#].*)?$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex FolderPattern();
}

/// <param name="Hash">What Google says the content adds up to: the same one is the same copy.</param>
public sealed record BluecoinsCopyInfo(string Hash, DateTimeOffset ModifiedAt);
