using PersonalFinance.BuildingBlocks.Domain;

namespace PersonalFinance.Modules.Integrations.Domain;

/// <summary>
/// A copy of Bluecoins as it was just before writing in it. The last ones are kept, so that a person can go back to
/// one in their phone if something went wrong.
/// </summary>
public sealed class BluecoinsOriginal : Entity, IOwned
{
    /// <summary>How many are kept for each person and book.</summary>
    public const int Kept = 3;

    private BluecoinsOriginal()
    {
    }

    private BluecoinsOriginal(Guid id) : base(id)
    {
    }

    public Guid WorkspaceId { get; private set; }

    public Guid OwnerUserId { get; private set; }

    /// <summary>When the phone made it.</summary>
    public DateTimeOffset CopiedAt { get; private set; }

    public DateTimeOffset SavedAt { get; private set; }

    public byte[] Content { get; private set; } = null!;

    public static BluecoinsOriginal Keep(Guid workspaceId, Guid ownerUserId, DateTimeOffset copiedAt, byte[] content, DateTimeOffset now) => new(NewId())
    {
        WorkspaceId = workspaceId,
        OwnerUserId = ownerUserId,
        CopiedAt = copiedAt,
        SavedAt = now,
        Content = content
    };
}
